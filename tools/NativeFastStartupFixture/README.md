# Native Fast startup regression

Uses an isolated, hidden Electron window with its own temporary profile and no
credentials. The test invokes the production startup gate and response worker
via reflection. It never connects to or restarts an existing Codex process.

Prerequisites: .NET 10 Windows Desktop, the repository's Electron dependency
installed for Windows, and the reviewed `887074.1b23f2c72c.js` source extracted
from the matching installed client (not redistributed in this repository).

```
dotnet run --project tools/NativeFastStartupFixture/Transport.csproj -- REPO_ROOT normal FIXTURE_DIRECTORY
dotnet run --project tools/NativeFastStartupFixture/Transport.csproj -- REPO_ROOT changed FIXTURE_DIRECTORY
dotnet run --project tools/NativeFastStartupFixture/Transport.csproj -- REPO_ROOT late FIXTURE_DIRECTORY
```

`normal` requires first-execution API Fast access plus same-loader read-back and
load verification. `changed` requires passing an unknown revision unchanged.
`late` requires an already-loaded page to remain untouched and never report a
false success. Every mode requires exactly one document load. Port 19366 must
be free; the test refuses a pre-existing listener. No model requests are sent.
