# Building GameShelf

## Develop on Windows x64

Install the .NET 10 SDK with the Windows desktop targeting pack. Restore from NuGet. Run from a clean source tree.

~~~powershell
dotnet restore GameShelf.sln
dotnet build GameShelf.sln -c Release --no-restore
dotnet run --project src/GameShelf.App -c Release --no-build
dotnet test tests/GameShelf.Tests -c Release --no-build -- xunit.parallelizeTestCollections=false
~~~

To build a self-contained Windows folder, run the following from the solution root.

~~~powershell
dotnet publish src/GameShelf.App/GameShelf.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o publish/standalone
~~~

To build the installer, install [Inno Setup 6](https://jrsoftware.org/isinfo.php) and run `ISCC installer\GameShelf.iss`. The result is `dist\GameShelf-Setup.exe`. Pushing a `v*` tag makes GitHub build the same installer and publish it, see [release.yml](../.github/workflows/release.yml).

For a distribution build, keep Secrets.local.json absent. A local direct-provider build can embed developer credentials. Use the optional proxy for shared secrets. The supplied preview contains no local secrets file. See [the architecture notes](../ARCHITECTURE.md) for the design and [the test report](verification.md) for verification and release checks.
