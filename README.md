# SynmerScript

[![CI](https://github.com/SynmerDev/SynmerScript/actions/workflows/ci.yml/badge.svg)](https://github.com/SynmerDev/SynmerScript/actions/workflows/ci.yml)

English | [简体中文](README_CN.md)

SynmerScript is the next-generation scripting language for SynmerEngine. It compiles a [subset of C#](docs/agent_docs/language-subset.md) to 32-bit WebAssembly (wasm32).

This repository contains the compiler, a garbage-collected runtime written in C, and a local C# host that runs scripts with Wasmtime.

## Project goals

- **Keep scripting familiar**: Give C# developers the syntax, type checking, and Roslyn diagnostics they already know.
- **Support fast, sandboxed execution**: Compile game scripts and third-party mods to WebAssembly to run them efficiently while protecting the engine from harmful mod code.
- **Support dynamic linking across modules**: Link separately compiled game scripts and mods at load time so they can share objects, extend classes, and call virtual and interface methods across module boundaries.
- **Enable zero-copy access from C++**: Give supported plain old data (POD) types C-compatible layouts so the engine can read them directly from WebAssembly memory through typed pointers.

## Repository layout

| Path | Contents |
| --- | --- |
| [`frontend/`](frontend/) | Compiler CLI, Roslyn integration, language checks, and type layout computation |
| [`backend/`](backend/) | WebAssembly code generation, host entry points, and Binaryen integration |
| [`runtime/`](runtime/) | C runtime, its WebAssembly build target, and the C# Wasmtime host |
| [`build/`](build/) | MSBuild targets for installing Binaryen and Zig |
| [`tests/`](tests/) | xUnit tests for the compiler, runtime, and host |
| [`docs/`](docs/) | Design notes, language reference, and implementation details |

## Quick start

Install the .NET 8 SDK and run the commands below from the repository root.

On **Windows x64**, install Binaryen 123 and Zig 0.13.0 in `.tools/` with the bootstrap target.

```sh
dotnet build -t:Bootstrap
```

For manual setup on any platform, skip the bootstrap target and add Binaryen's `wasm-opt` to your `PATH`. The C runtime targets `wasm32-wasi`. If you use Zig, add `zig` to your `PATH`. If you use Clang, install the WASI SDK and add its `bin` directory to your `PATH` so the build can find the SDK's `clang` and `wasm-ld`.

### Build and run a script

Build the compiler, runtime, and host.

```sh
dotnet build
```

Save this script as `tmp/Combat.cs`. Create the `tmp/` directory first if needed.

```csharp
public static class Combat
{
    public static int Damage(int attack, int armor) =>
        attack > armor ? attack - armor : 0;
}
```

Compile the script, export `Combat.Damage` as `hit`, and call it with an attack power of 25 and an armor rating of 10.

```sh
dotnet run --no-build -- --export Combat.Damage=hit tmp/Combat.cs
dotnet run --project runtime --no-build -- tmp/Combat.wasm hit 25 10
```

The host prints `15`. The compiler writes three files next to the source.

| File | Purpose |
| --- | --- |
| `Combat.wasm` | Executable module with an embedded manifest. The host loads this file. |
| `Combat.json` | A readable copy of the module manifest, including type layouts and dependencies. |
| `Combat.ref.dll` | Reference assembly for compiling other scripts against this module. |

## How it works

The [frontend](frontend/) uses Roslyn to parse and type-check C# source, then computes field layouts. The [backend](backend/) emits WebAssembly text and uses Binaryen to assemble and optimize it.

At load time, the [host](runtime/) resolves imports between script modules and links them to the [C runtime](runtime/synmer.c). It assigns global type IDs and builds a shared WebAssembly function table for virtual and interface dispatch.

Game scripts and mods share one linear memory and a heap managed by a non-moving mark-and-sweep collector. Isolation between mods is outside the scope of this design.

The compiler records field offsets, sizes, and alignment in the module manifest. The C++ API for direct access to script data is planned as part of the engine integration.

## Running unit tests

After setting up the [build tools](#quick-start), run the full xUnit suite from the repository root. The tests compile and execute scripts using the compiler and host built from this checkout.

```sh
dotnet test tests/SynmerScript.Tests.csproj
```

Use `--filter` to run a single test class or method.

```sh
# Run all garbage collection tests in GcTests
dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~GcTests"

# Run CallsAndCopies with and without script optimization
dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~ExecutionTests.CallsAndCopies"
```

## Further reading

Detailed documentation in Chinese covers the [compiler and build options](docs/agent_docs/compiler.md), [runtime and host](docs/agent_docs/runtime.md), [memory model](docs/agent_docs/memory-model.md), and [test coverage](docs/agent_docs/tests.md).
