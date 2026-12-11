---
id: wiki-dotnet-10
title: "SQLFlow runs on .NET 10, the long-term support release, and keeps what .NET 9 did where the new defaults differ"
type: decision
summary: "Why SQLFlow moved to .NET 10, why the SDK rolls forward within 10.0 only, and which .NET 10 defaults it overrides to keep running as it did."
keywords:
  - dotnet 10
  - net10.0
  - long-term support
  - global.json rollForward
  - ef core 10
  - parameterized collections
  - openjson
  - 2100 parameters
  - ipnetwork
  - ubuntu 24.04 images
sourceRefs:
  - Directory.Build.props
  - Directory.Packages.props
  - global.json
  - src/SqlFlow.Catalog/CatalogDatabase.cs
  - src/SqlFlow.Catalog/RunQueueStore.cs
  - src/SqlFlow.ControlPlane/Configuration/ControlPlaneOptions.cs
  - src/SqlFlow.ControlPlane/Hosting/ControlPlaneHost.cs
  - Dockerfile
  - Dockerfile.worker
  - Dockerfile.pbix-extractor
referenceRefs:
  - guide-getting-started
  - concept-control-plane
updated: 2026-12-11
---

# SQLFlow runs on .NET 10, the long-term support release, and keeps what .NET 9 did where the new defaults differ

## Why it moved

.NET 9 left Microsoft's support on 2026-11-10: its runtime, its container images, and ASP.NET Core and EF Core 9 get
no more security fixes. Every project now targets `net10.0`. .NET 10 is the long-term support release, supported to
November 2028. SQLFlow's Microsoft.Extensions and System.* pins already sat on the 10.0 servicing line (10.0.16), so the
move changed the target framework and the ASP.NET Core and EF Core packages, which went from 9.0.23 to 10.0.16, not the
servicing line of every other pin.

## The SDK rolls forward within 10.0 only

`global.json` asks for SDK 10.0.100 with `rollForward: latestFeature`: a build takes the newest 10.0 SDK installed and
never a newer major. That rule came from an incident under .NET 9, when `global.json` rolled forward to any major: a
runner image added the next major's SDK, every CI build moved to it, and its new analyzers failed the warnings-as-errors
build while the container images still built on the old one. So CI, the images, the local setup and the contributing
guide compile with one SDK line.

## Where .NET 10's defaults would have changed behaviour

Each override keeps what SQLFlow did on .NET 9, where a new default would have changed a running estate.

- **A list a query filters by stays one parameter.** EF Core 10 sends `ids.Contains(x)` as a parameter per value by
  default, and SQL Server refuses a command with more than 2,100 parameters, so a fan-out or a cleanup over a few
  thousand runs would have failed. The catalog's options keep the single `OPENJSON` parameter EF Core 9 sent
  (`UseParameterizedCollectionMode(ParameterTranslationMode.Parameter)`). EF Core's third mode, constants, was not taken: it
  writes the values into the statement, so every distinct list is a new statement with a plan of its own. `CatalogListParameterTests` reads the SQL each way of building the
  options generates.
- **A trusted-proxy entry with bits past its prefix still parses.** ASP.NET Core 10 takes `System.Net.IPNetwork` for
  the known networks, and that type refuses a base address with bits set past its prefix, which the old type accepted.
  A configured `10.0.0.1/8` would have stopped the control plane at start, so `ProxyOptions.ParseNetwork` clears those
  bits and the entry still trusts `10.0.0.0/8`.
- **The run-ending setter is an action.** EF Core 10 takes `ExecuteUpdate`'s setters as an action on a builder instead of
  an expression, so the shared setter that ends a run without an artifact became one; what it writes is unchanged.

## The images

The images build on `sdk:10.0` and run on `aspnet:10.0` and `runtime:10.0`. Microsoft publishes .NET 10's Linux images
on Ubuntu (24.04, the default tag, and 26.04), Alpine and Azure Linux, not on Debian, so the default tag replaced the
Debian base. Its runtime image already carries OpenSSL for .NET itself (`libssl3t64`), which the bundled native git
library also uses, so the separate `libssl3` install went. The Power BI extractor's native stage builds on Ubuntu 24.04
too, to link against the libraries its runtime image installs.

## Packages the framework now carries

On .NET 10 the shared framework provides `System.Diagnostics.DiagnosticSource`, `System.Text.Encoding.CodePages`, and,
in an ASP.NET Core project, `Microsoft.Extensions.Identity.Core`, so the projects that referenced them as packages no
longer do (NU1510). `Microsoft.Bcl.Cryptography`, which the IdentityModel stack asks for at 10.0.2 on `net10.0`, is pinned
at 10.0.16, past advisory GHSA-jhxf-6qff-p2jg.
