# Small business suite

A hotel front desk, a shop till, stock, construction projects and the books, as one web suite for small businesses in the
Philippines. It runs in the browser of a phone, a tablet or a computer, on [barakoCMS](../../README.md) as the server.

- **Hotel**: bookings and a room calendar, check in and out, bills, deposits, housekeeping, cashier shifts and the day's report.
- **Till and stock**: sales, returns, layaway, accounts of customers, deliveries, counts and stock cards.
- **Construction**: estimates, costs, billing and retention.
- **Books**: the day posted to a journal, vouchers, deposits, ledgers and statements.

Everybody signs in with an account and sees what their position needs. When the internet or the server is gone, work goes on: entries stay
on the device and are sent once, in order, when it is back. The server gives the numbers, so an entry made offline has its number later.

**It does not** issue official receipts or invoices, and it does not send anything to the BIR. Every print says that it is not an official
receipt. The tax rates it starts with are not confirmed: have your accountant check them before the first real day.

## Try the practice copy

No server and no account are needed. The made-up businesses live in your browser only. From this folder:

```bash
python3 -m http.server 8000 -d web
```

Then open <http://localhost:8000>. Change the person or the business with the button at the bottom left. Opening `web/index.html` as a
file does not work, because browsers do not load modules that way.

## Install it for a business

You need one computer that stays on (4 GB of memory, 20 GB of free disk), [Docker](https://docs.docker.com/get-docker/) with Compose,
[Node 22](https://nodejs.org), and this repository. In your router, give that computer a fixed address, for example `192.168.1.10`.

**1. Settings.** Fill in the address and four passwords. `settings.txt` stays on this computer and is not part of the repository.

```bash
cd examples/small-business-suite/deploy
cp settings.example.txt settings.txt
```

**2. Start.** The first time builds the server from this repository, which takes several minutes and needs the internet.

```bash
docker compose --env-file settings.txt up -d --build --wait
```

**3. Prepare the business.** Copy `rooms.example.csv` and `staff.example.csv` to a folder of your own, write your rooms, prices and people in
them, then answer the questions of:

```bash
node ../tools/setup-business.mjs
```

It installs the package, the ways to pay, the chart of accounts, the tax settings (marked not confirmed), the rooms with their prices, and an
account for each person. The staff passwords go into a file outside the repository, `suite-passwords.csv` in your home folder unless you name
another. Nothing is printed. Run it again whenever there are new rooms or new people: what is there stays as it is.

One person at a time, with the same tool. It asks for the address of the server and the password of the administrator:

| When | Add this to `node ../tools/setup-business.mjs` |
| :--- | :--- |
| Somebody on the list in Setup, Staff needs to sign in | `--sign-in "Maria Reyes=maria"` |
| A forgotten password | `--new-password maria` |
| Another role | `--role "maria=Front desk"` |
| Somebody left: locked at once, on every device | `--left maria` |
| Somebody is back | `--back maria` |

The owner cannot do this on the screen, because the server lets only its administrator lock an account or give a role. Marking somebody as left in
Setup, Staff only takes the name off the lists to choose from, and the screen says so until the sign-in is locked. `--help` lists the rest.

**4. Trust the address.** See HTTPS below.

**5. Sign in** at `https://192.168.1.10` with a name from the staff file, such as `carla`. Use the `admin` account for setting up only. In
Setup, This device says when everything is on the device and it can work without internet. Then have your accountant confirm the tax settings.

**6. Try it before you rely on it.** Do the [ten-minute check](docs/phone-check.md) on one Android phone and one iPhone. **It has not been done yet**: the
suite was tried only in a desktop browser at the size of a phone. Then use it beside your present method for a week, as in the
[pilot week](docs/pilot-week.md). [What the suite cannot stop](docs/known-limits.md) lists what to watch.

### HTTPS

Browsers keep a page for offline use only when it comes over HTTPS that the device trusts, so this part cannot be skipped. There are two ways.

- **A certificate made here** (`TLS_WITH=internal`, the way it starts). It works without the internet and without a domain name, but every
  device has to accept it once: open `http://192.168.1.10/suite-certificate.crt` on it, then
  - Android: Settings, Security, Install a certificate, CA certificate, and choose the file.
  - iPhone and iPad: open it in Safari and allow the profile, install it under Settings, General, VPN and Device Management, then switch it on
    under General, About, Certificate Trust Settings.
  - Windows: open the file, Install Certificate, Local Machine, Trusted Root Certification Authorities.

  Until then the browser warns, and nothing is kept for offline use. A device that accepts it trusts any certificate this computer makes, so
  lock the computer and let only shop devices accept it. That first download is not protected: do it on your own network.
- **A name of your own**, such as `hotel.example.com` (`SITE_ADDRESS` is the name, `TLS_WITH` your e-mail address). No device has to accept
  anything. It works only if the name leads to this computer from the internet, with ports 80 and 443 forwarded to it, and then the sign-in
  page is open to the internet too.

### Backups

The database is saved every night at 2, checked, and kept for 30 days, on the same computer. That does not help when the computer is
stolen or breaks, so take a copy away every week:

```bash
docker compose --env-file settings.txt cp db-backup:/backups /media/usb/suite-backups
```

To put one back, `./restore.sh` lists them and `./restore.sh <name or file>` restores one, after asking. Everything entered since that
backup is lost, except what still waits on a device. Try it once before you rely on it.

### Your data as spreadsheets

```bash
node ../tools/save-copy.mjs ~/hotel-copy
```

It writes one file for each kind of entry, voided ones too, which any spreadsheet program opens. Use it when you stop, or to keep a copy that does not
need the suite. The files hold guest details: keep them where only the owner can open them. To put data back into the suite, use a backup.

### Phones and guest details

An entry waiting to be sent stays on the device as plain text in the browser's storage. The screen shows it only to the person who made it and to
supervisors, but somebody who gets into the phone itself could read it. That includes the ID number and name of a senior or a person with
a disability when they got a discount, because the server needs them to accept the entry. Lists read before stay on the device too, so that it works without internet.

They are not encrypted by the suite, on purpose. The only honest key would come from the password, and then a forgotten or renewed password would
make waiting sales unreadable for good, and a supervisor could not send them for somebody who left. A key kept beside them would protect nothing.

What a small hotel should do:

- Put a screen lock on every phone, tablet and computer. Phones of today encrypt what they hold while they are locked.
- One person for each phone is best. On a shared one, everybody signs in with their own name.
- Before handing over, going home, or lending a phone, wait for "Everything is sent", then sign out.
- When a phone is lost, give its user a new password the same day: `node ../tools/setup-business.mjs --new-password maria`.
- When somebody leaves, lock their sign-in the same day: `node ../tools/setup-business.mjs --left maria`.
- Before you sell or give a phone away, clear the browser's data for this address, or reset the phone.

### A newer version

Choose a quiet hour. Nobody can work from step 2 to step 6, so the new screens never meet the old server. Keep this order.

1. On every device, send what waits. Each must show Connected, everything is sent.
   Close every shift. A person with two open shifts of the same day stops step 5, because from edition 0.3.40 each person has one.
2. Close the door, take a backup, and copy it away as described above. `git rev-parse HEAD` tells which edition you have now: write it down.

   ```bash
   docker compose --env-file settings.txt stop caddy
   docker compose --env-file settings.txt exec db-backup sh /tmp/backup_job.sh
   ```

3. Bring this repository up to date.
4. Start the new server. The door stays closed.

   ```bash
   docker compose --env-file settings.txt up -d --build --wait app
   ```

5. Renew the package. It tries every change before it makes one. The questions are the same as the first time.

   ```bash
   node ../tools/setup-business.mjs --upgrade
   ```

6. When it says Ready, open the door: `docker compose --env-file settings.txt up -d --wait`.

Sign in for step 5 with the administrator of the server. From edition 0.3.40 every role of the staff may see entries marked as sensitive or hidden, so that
nobody can put money into a drawer or on a bill that the others do not see. The server lets only somebody who holds these two rights, `view_sensitive` and
`view_hidden`, give them to a role: the administrator does. The ID number and birth date of a guest stay hidden from the roles that do not need them.

If step 5 says Stopped, it also says what it found and that nothing was changed, or that it was put back. Bring the repository back to the edition
you wrote down (`git checkout` and that number), then do step 4 and step 6. If it says that something could not be put back, or it was cut off, restore the
backup of step 2 before step 6.

### When something is wrong

| What you see | What to do |
| :--- | :--- |
| "No internet" on every device | `docker compose --env-file settings.txt ps` shows what is not running; `up -d` starts it again |
| "Not saved yet" | The server is slow or does not answer. The entry is kept and sent again by itself, which can take ten minutes. Do not enter it a second time |
| "Not accepted" with a number | Press it. Each entry says why the server refused it: correct the cause and send again, or take it out and type it again. For a payment, when another device wrote on the same account first, press "Enter it again": it shows what changed before it is sent. What was typed stays readable there, and can be printed |
| "This shift is closed" | The shift was closed on another device while this one had no internet. Press Enter in an open shift: the entries keep their day, or carry it in a note. The closed shift shows that money as over, the other one as short |
| "Waits for that person" | Somebody else made it on this device. It goes when they sign in here, or a supervisor sends it in their own name |
| A warning about the clock | The device's time is wrong, so entries would get the wrong time. Set date and time to automatic on that device |
| "Sign in again" | The session ended. Sign in with the same name, and what waited is sent |
| The address changed | Put the new one in `settings.txt`, run `up -d` again, and open the new address on each device |

Send what waits on a device before its address changes: the browser keeps entries for one address only.

## For developers

| Folder | What is in it |
| :--- | :--- |
| `web/` | The client: plain modules, no build step. `web/shell/KIT.md` is the guide to its screens |
| `package/` | The barakoCMS package: `parts/` is written by hand, `dist/` by `tools/build-package.mjs` |
| `deploy/`, `tools/` | What the installation above uses |
| `tests/` | `node --test tests/*.test.mjs`, and `tests/browser/` with Playwright. `tests/run-with-server.mjs` runs all those that need a real server, each on a server of its own |

A server upgrades only to a higher version of the package, so `tools/build-package.mjs` takes the next one by itself when the content changed. The last
one is in `package/edition.json`: commit it with the change, and a test fails when the two do not belong together.
`tools/upgrade-package.mjs` changes what an install refuses to: the steps, the uniqueness rules and who may read a field of a type.

`tests/browser/offline-live.spec.mjs` tries lost internet, reloads and refused entries on a server prepared as above.
