<div align="center">
  <img src="https://raw.githubusercontent.com/BaryoDev/barakoCMS/master/assets/icon.png" width="96" height="96" alt="BarakoCMS.Kubernetes logo" />
  <h1>BarakoCMS.Kubernetes</h1>
  <p><em>Cluster status for the monitoring surface, when the API runs in Kubernetes.</em></p>
</div>

---

Adds `GET /api/monitoring/k8s`, which reports the cluster's nodes (name, ready or not ready, role,
kubelet version) and the deployments in the `default` namespace (replicas wanted and available). It
used to be part of the core. It is a module so the Kubernetes client library stays out of every
host that does not run in a cluster.

## Enable it

```sh
dotnet add package BarakoCMS.Kubernetes
```

```csharp
builder.Services.AddBarakoCMS(builder.Configuration);

var app = builder.Build();
app.UseBarakoCMS();
```

The package reference plus a restart is the install. `AddBarakoCMS` finds every module in the
application's dependency context, and `BarakoCMS:Modules:Enabled` decides which of them run
(`BarakoCMS__Modules__Enabled=Kubernetes`). Unset, every referenced module runs and the API logs
one warning saying so. To name it by hand instead, put
`modules.Add(new BarakoCMS.Kubernetes.KubernetesModule())` in the `AddBarakoCMS` callback;
discovery skips a type the host already added.

Neither published image includes it (`ghcr.io/baryodev/barako-cms` and `barako-cms-decaf`), so the
cluster client stays out of them. Run your own host, the way the lean core is run for any module
(see section 9 of `docs/delivering-a-client-project.md`), with this package referenced from
it.

The module only reads the cluster when it is switched on. Set `Kubernetes__Enabled=true`, or save
`Kubernetes__Enabled` as `true` through `POST /api/settings` (a saved value wins over the
environment, and applies without a restart). It is off by default, so adding the package changes
nothing until then.

## Endpoints

| Method & path | Purpose | Access |
|---|---|---|
| `GET /api/monitoring/k8s` | Cluster status: connection method, nodes, deployments in `default` | `view_monitoring` (the seeded `Admin` and `SuperAdmin` roles hold it) |

The capability is core's, the one the other monitoring routes ask for, so the module declares none
and grants none. A `monitor:read` API key is refused: that scope opens the per-check health read
and the overview and nothing else under `/api/monitoring`.

The response is the same document the route returned from the core:
`isInCluster`, `isConnected`, `connectionMethod` (`InCluster`, `LocalConfig` or `None`), `nodes`,
`deployments` and `error`. When monitoring is off or no cluster can be reached, `isConnected` is
false and `error` says which. A client that cannot be built at start is retried with a backoff
rather than left off until a restart.

## Reaching the cluster

In a pod the module uses the service account the cluster mounts, so give it read on nodes and on
deployments in `default`. Outside a pod it reads the local kubeconfig, which is only meant for
development: do not bind a kubeconfig into a container, since it carries every context and token in
it.

## Without the module

On a host that does not run it, which includes both published images, the route answers 404, and `POST /api/settings` refuses a
`Kubernetes__` key with a message naming this package (saving `false` or an empty value is still
accepted for a switch that is already stored, so it can be turned off). If `Kubernetes:Enabled` is
`true` in configuration, or was saved as a setting, and the module is not loaded, the API logs one
warning at startup that names this package.

## Compatibility

HTTP contract version 1 (`httpContractVersion` in `GET /api/meta/describe`). Built against
barakoCMS 6.0.

## Part of barakoCMS

This is an optional module for [barakoCMS](https://github.com/BaryoDev/barakoCMS), an open-source
headless CMS for .NET 10. Every module is published under the `barakocms-module` tag, so a single
search on nuget.org returns the whole set.

Contributions are welcome, including a module icon or other design work. See
[CONTRIBUTING.md](https://github.com/BaryoDev/barakoCMS/blob/master/CONTRIBUTING.md).

Licensed under [MIT](LICENSE).

If barakoCMS is useful to you, a star on the [repository](https://github.com/BaryoDev/barakoCMS) helps other people find it.
