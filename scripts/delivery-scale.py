#!/usr/bin/env python3
"""
Measures public delivery, search and entry creation against one content type holding many entries.

    python3 scripts/delivery-scale.py --image barakocms:local --entries 20000 --out scale.json

It starts its own Postgres and API containers, creates one blog post through the API, copies that
row in the database until the type holds --entries published posts, and then drives each request
from --connections clients that send the next request as soon as the last one answers. The number
reported is therefore what the server can do, not a fixed rate it was asked for. Everything it
started is removed at the end.

What to know when reading the numbers:

  - The copied posts are rows in the content table only. They have no event history.
  - The global limit of 100 requests a minute per address is raised, because all of the load comes
    from one address. The response cache is off, its default, unless --cache is given.
  - The API is held to 2 CPUs and 1 GB. Postgres runs with the quickstart's settings and shares the
    rest of the machine with the clients, so compare two images on the same machine only.
  - A request that fails or passes --timeout counts as an error and its time is not in the
    percentiles.

Python standard library and docker only.
"""

import argparse
import http.client
import json
import platform
import random
import subprocess
import sys
import threading
import time
import uuid

DB_PASSWORD = "scale-not-a-real-password"
ADMIN_PASSWORD = "Scale-not-a-real-password-1"
COMMON_WORD = "coffee"
RARE_WORD = "quetzalcoatlus"

SEED_SQL = """
CREATE TEMP TABLE template AS
  SELECT * FROM mt_doc_contents WHERE data->'Data'->>'Slug' = 'post-1' OR data->'Data'->>'slug' = 'post-1';
INSERT INTO mt_doc_contents ({columns})
SELECT {values}
FROM template t
CROSS JOIN generate_series(2, {entries}) n
CROSS JOIN LATERAL (SELECT md5(n::text)::uuid AS id) k
CROSS JOIN LATERAL (
  SELECT string_agg((ARRAY['roast','bean','farm','water','grind','market','village','harvest','cup',
    'morning','river','mountain','trade','season','paper','filter','steam','sugar','milk','{common}'])
    [1 + (hashtext(n::text || ':' || w::text) & 1023) % 20], ' ') AS body
  FROM generate_series(1, {words}) w) b;
VACUUM (ANALYZE) mt_doc_contents;
"""


def docker(*args, stdin=None):
    done = subprocess.run(["docker", *args], input=stdin, capture_output=True, text=True)
    if done.returncode != 0:
        raise SystemExit(f"docker {args[0]} failed: {done.stderr.strip()[-600:]}")
    return done.stdout.strip()


class Stack:
    """One Postgres and one API on a private network, removed on exit."""

    def __init__(self, image, cache, tag):
        self.image, self.cache = image, cache
        self.net, self.pg, self.api = f"scale-{tag}", f"scale-pg-{tag}", f"scale-api-{tag}"

    def __enter__(self):
        try:
            self.start()
        except BaseException:
            self.__exit__()
            raise
        return self

    def __exit__(self, *_):
        for name in (self.api, self.pg):
            subprocess.run(["docker", "rm", "-f", "-v", name], capture_output=True)
        subprocess.run(["docker", "network", "rm", self.net], capture_output=True)

    def start(self):
        docker("network", "create", self.net)
        docker("run", "-d", "--name", self.pg, "--network", self.net, "--network-alias", "postgres",
               "--shm-size", "256m",
               "-e", "POSTGRES_DB=barakocms", "-e", "POSTGRES_USER=postgres",
               "-e", f"POSTGRES_PASSWORD={DB_PASSWORD}", "postgres:16-alpine", "postgres",
               "-c", "max_connections=100", "-c", "shared_buffers=512MB", "-c", "effective_cache_size=1GB",
               "-c", "work_mem=4MB", "-c", "random_page_cost=1.1", "-c", "jit=off")
        for _ in range(120):
            ready = subprocess.run(["docker", "exec", self.pg, "pg_isready", "-h", "127.0.0.1", "-U", "postgres"],
                                   capture_output=True)
            if ready.returncode == 0:
                break
            time.sleep(0.5)
        else:
            raise SystemExit("postgres never became ready")
        connection = f"Host=postgres;Database=barakocms;Username=postgres;Password={DB_PASSWORD}"
        docker("run", "-d", "--name", self.api, "--network", self.net, "--cpus", "2", "--memory", "1g",
               "-p", "127.0.0.1::8080",
               "-e", "ASPNETCORE_ENVIRONMENT=Production", "-e", "Database__AllowSuperuser=true",
               "-e", "AllowedHosts=localhost;127.0.0.1",
               "-e", f"ConnectionStrings__DefaultConnection={connection}",
               "-e", "JWT__Key=scale-not-a-real-key-at-least-32-characters",
               "-e", "InitialAdmin__Username=admin", "-e", f"InitialAdmin__Password={ADMIN_PASSWORD}",
               "-e", "Seed__DemoContent=false", "-e", "Swagger__Enabled=false",
               "-e", "RateLimiting__Global__PermitLimit=100000000",
               "-e", f"Delivery__ResponseCache__Enabled={'true' if self.cache else 'false'}",
               self.image)
        self.port = int(docker("port", self.api, "8080/tcp").splitlines()[0].rsplit(":", 1)[1])
        for _ in range(600):
            try:
                if self.request("GET", "/health/ready")[0] == 200:
                    return
            except OSError:
                pass
            except http.client.HTTPException:
                pass
            time.sleep(0.3)
        raise SystemExit("the API never became ready: " + docker("logs", "--tail", "20", self.api))

    def request(self, method, path, body=None, token=None, timeout=60):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=timeout)
        try:
            headers = {"Content-Type": "application/json"}
            if token:
                headers["Authorization"] = f"Bearer {token}"
            connection.request(method, path, json.dumps(body) if body is not None else None, headers)
            answer = connection.getresponse()
            return answer.status, answer.read()
        finally:
            connection.close()

    def call(self, method, path, body=None, token=None):
        status, answer = self.request(method, path, body, token)
        if status >= 300:
            raise SystemExit(f"{method} {path} answered {status}: {answer[:300]!r}")
        return json.loads(answer) if answer else None

    def sql(self, text):
        return docker("exec", "-i", self.pg, "psql", "-h", "127.0.0.1", "-U", "postgres", "-d", "barakocms",
                      "-v", "ON_ERROR_STOP=1", "-qAt", stdin=text)


def post(number, body):
    return {"contentType": "post", "status": "Published",
            "data": {"Title": f"Post {number}", "Slug": f"post-{number}", "Body": body}}


def seed(stack, entries, words):
    token = stack.call("POST", "/api/auth/login", {"username": "admin", "password": ADMIN_PASSWORD})["token"]
    stack.call("POST", "/api/content-types/blueprints/blog", {}, token)
    stack.call("POST", "/api/contents", post(1, f"First post about the {RARE_WORD}."), token)
    columns = stack.sql("SELECT column_name FROM information_schema.columns WHERE table_name = 'mt_doc_contents' "
                        "AND is_generated = 'NEVER' ORDER BY ordinal_position;").splitlines()
    data = ("jsonb_set(jsonb_set(t.data, '{Id}', to_jsonb(k.id::text)), '{Data}', (t.data->'Data') || "
            "jsonb_build_object('Title', 'Post ' || n, 'Slug', 'post-' || n, 'Body', b.body))")
    data = (f"jsonb_set(jsonb_set({data}, '{{CreatedAt}}', to_jsonb(now() - n * interval '1 minute')), "
            "'{UpdatedAt}', to_jsonb(now() - n * interval '1 minute'))")
    replaced = {"id": "k.id", "data": data, "mt_version": "gen_random_uuid()"}
    stack.sql(SEED_SQL.format(columns=", ".join(columns), entries=entries, words=words, common=COMMON_WORD,
                              values=", ".join(replaced.get(c, f"t.{c}") for c in columns)))
    held = int(stack.sql("SELECT count(*) FROM mt_doc_contents WHERE data->>'ContentType' = 'post';"))
    if held != entries:
        raise SystemExit(f"expected {entries} posts, the table holds {held}")
    return token


def percentile(ordered, share):
    return round(ordered[min(len(ordered) - 1, int(len(ordered) * share))], 1) if ordered else None


def drive(stack, make_request, connections, seconds, timeout, token=None, expected=(200, 201)):
    """Closed loop: every client sends its next request when the last one answers."""
    times, errors, lock = [], {}, threading.Lock()
    begin = time.monotonic()
    end = begin + seconds

    def client(index):
        chooser = random.Random(index)
        link = http.client.HTTPConnection("127.0.0.1", stack.port, timeout=timeout)
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = f"Bearer {token}"
        while time.monotonic() < end:
            method, path, body = make_request(chooser)
            sent = time.monotonic()
            try:
                link.request(method, path, json.dumps(body) if body is not None else None, headers)
                answer = link.getresponse()
                answer.read()
                outcome = None if answer.status in expected else str(answer.status)
            except (OSError, http.client.HTTPException) as fault:
                outcome = type(fault).__name__
                link.close()
            took = (time.monotonic() - sent) * 1000
            with lock:
                if outcome is None:
                    times.append(took)
                else:
                    errors[outcome] = errors.get(outcome, 0) + 1
        link.close()

    clients = [threading.Thread(target=client, args=(i,)) for i in range(connections)]
    for c in clients:
        c.start()
    for c in clients:
        c.join()
    elapsed = time.monotonic() - begin
    times.sort()
    return {"per_second": round(len(times) / elapsed, 1), "ok": len(times), "errors": errors,
            "p50_ms": percentile(times, 0.50), "p95_ms": percentile(times, 0.95), "p99_ms": percentile(times, 0.99)}


def targets(entries):
    def created(chooser):
        return "POST", "/api/contents", post(uuid.UUID(int=chooser.getrandbits(128)).hex, "A new post.")
    return {
        "point": lambda c: ("GET", f"/api/public/post/post-{c.randint(1, entries)}", None),
        "missing": lambda c: ("GET", f"/api/public/post/nothing-{c.randint(1, entries)}", None),
        "list": lambda c: ("GET", "/api/public/post?pageSize=20", None),
        "search_common": lambda c: ("GET", f"/api/public/post/search?q={COMMON_WORD}", None),
        "search_rare": lambda c: ("GET", f"/api/public/post/search?q={RARE_WORD}", None),
        "create": created,
    }


def main():
    p = argparse.ArgumentParser(description=__doc__.splitlines()[1])
    p.add_argument("--image", required=True, help="the API image to measure")
    p.add_argument("--entries", type=int, default=20000, help="published entries in the type (default: 20000)")
    p.add_argument("--words", type=int, default=300, help="words in each entry's body (default: 300)")
    p.add_argument("--connections", type=int, default=16, help="clients at the same time (default: 16)")
    p.add_argument("--seconds", type=float, default=20, help="seconds for each request kind (default: 20)")
    p.add_argument("--timeout", type=float, default=35, help="seconds before a request is an error (default: 35)")
    p.add_argument("--only", help="comma separated request kinds, default all")
    p.add_argument("--cache", action="store_true", help="turn the response cache on")
    p.add_argument("--out", help="write the numbers as JSON to this file")
    options = p.parse_args()

    kinds = targets(options.entries)
    chosen = options.only.split(",") if options.only else list(kinds)
    unknown = [k for k in chosen if k not in kinds]
    if unknown:
        raise SystemExit(f"unknown request kind: {', '.join(unknown)}. Known: {', '.join(kinds)}")

    results = {}
    with Stack(options.image, options.cache, uuid.uuid4().hex[:8]) as stack:
        began = time.monotonic()
        token = seed(stack, options.entries, options.words)
        print(f"{options.entries} posts ready in {time.monotonic() - began:.0f}s", file=sys.stderr)
        for kind in chosen:
            r = drive(stack, kinds[kind], options.connections, options.seconds, options.timeout,
                      token if kind == "create" else None, (404,) if kind == "missing" else (200, 201))
            results[kind] = r
            print(f"{kind:14} {r['per_second']:>8}/s  p50 {r['p50_ms']} ms  p95 {r['p95_ms']} ms  errors {r['errors']}",
                  file=sys.stderr)
        size = stack.sql("SELECT pg_total_relation_size('mt_doc_contents');")
        slug_index = stack.sql("SELECT to_regclass('mt_doc_contents_idx_slug_key') IS NOT NULL;") == "t"

    report = {"image": options.image, "entries": options.entries, "connections": options.connections,
              "seconds": options.seconds, "response_cache": options.cache, "arch": platform.machine(),
              "content_table_mb": round(int(size) / 1048576, 1), "slug_index": slug_index,
              "results": results}
    if options.out:
        with open(options.out, "w") as f:
            json.dump(report, f, indent=2)
            f.write("\n")
    else:
        print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
