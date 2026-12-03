# Gua QA

Shared execution and reporting infrastructure for the Gua ecosystem. .NET 10 / MIT.

## Development

```sh
dotnet restore Gua.QA.slnx
dotnet build Gua.QA.slnx -c Release
dotnet test Gua.QA.slnx -c Release
dotnet pack Gua.QA.slnx -c Release -o artifacts
```

## Packages

- `Gua.Execution`: independent library
- `Gua.Execution.Godot`: `Gua.Execution`
- `Gua.Execution.Unity`: `Gua.Execution`
- `Gua.Execution.Custom`: `Gua.Execution`
- `Gua.Cloud.Client`: independent library
- `Gua.Execution.Cloud`: `Gua.Execution`, `Gua.Cloud.Client`
- `Gua.QA.Runner`: `Gua.Execution`, `Gua.Execution.Cloud`
- `Gua.QA.Cli`: `Gua.Execution`
- `Gua.Reporting`: independent library
- `Gua.Reporting.Cloud`: `Gua.Reporting`, `Gua.Cloud.Client`

The projects are initially library scaffolds, not working providers or CLI tools. Runner and CLI are composition roots; no production project may reference either. The architecture test checks the declared project-reference graph. UI, Visual and Playtest remain independent products.

The default package version is 0.1.0-alpha.1. Override VersionPrefix and VersionSuffix in an individual project for independent releases. Pack one project with `dotnet pack src/Gua.Execution/Gua.Execution.csproj -c Release`. Release dependencies before dependents, and verify dependency versions in the generated NuGet manifests. CI builds, tests and packs on all three OSes; it never pushes packages to NuGet automatically. Actual publishing is tracked in #10.

Related: #1, #3–#12. Integration and executable entry points are implemented in later issues.

移植先と残置先、Cloud API、実行 ID と成果物の受け渡し、参照切替の手順は [Playtest 移植契約](docs/playtest-migration.md) を参照。
