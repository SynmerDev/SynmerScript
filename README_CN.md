# SynmerScript

[![CI](https://github.com/SynmerDev/SynmerScript/actions/workflows/ci.yml/badge.svg)](https://github.com/SynmerDev/SynmerScript/actions/workflows/ci.yml)

[English](README.md) | 简体中文

SynmerScript 是为 SynmerEngine 开发的下一代脚本语言。它采用 [C# 的语法子集](docs/agent_docs/language-subset.md)，编译目标为 32 位 WebAssembly（wasm32）。

本仓库包含 SynmerScript 编译器、C 运行时和本地 C# 宿主。运行时负责内存分配和垃圾回收，宿主通过 Wasmtime 执行脚本。

## 项目目标

- **降低 C# 开发者的上手成本**： 沿用 C# 开发者熟悉的语法、类型检查和 Roslyn 编译诊断。
- **在沙箱中高效执行脚本**： 将游戏脚本和第三方 MOD 编译为 WebAssembly，兼顾执行性能与沙箱隔离，保护引擎免受恶意 MOD 代码的破坏。
- **支持跨模块动态链接**： 游戏脚本和 MOD 可以独立编译，在加载时动态链接，从而跨模块共享对象、继承类、调用虚方法和接口方法。
- **支持 C++ 零拷贝访问**： 为支持的纯数据类型（POD）提供与 C 兼容的内存布局，让引擎能够通过相应类型的指针直接读取 WebAssembly 内存中的数据。

## 目录结构

| 路径 | 内容 |
| --- | --- |
| [`frontend/`](frontend/) | 编译器命令行入口、Roslyn 集成、语言子集检查和类型布局计算 |
| [`backend/`](backend/) | WebAssembly 代码生成、宿主调用入口和 Binaryen 集成 |
| [`runtime/`](runtime/) | C 运行时及其 WebAssembly 构建目标、基于 Wasmtime 的 C# 宿主 |
| [`build/`](build/) | 用于安装 Binaryen 和 Zig 的 MSBuild 目标 |
| [`tests/`](tests/) | 覆盖编译器、运行时和宿主的 xUnit 测试 |
| [`docs/`](docs/) | 设计文档、语言参考和实现细节 |

## 快速开始

安装 .NET 8 SDK，然后在仓库根目录执行以下命令。

在 **Windows x64** 上，可以通过 `Bootstrap` 目标将 Binaryen 123 和 Zig 0.13.0 安装到 `.tools/` 目录。

```sh
dotnet build -t:Bootstrap
```

如果使用其他平台或希望手动安装工具，请跳过这一步，将 Binaryen 的 `wasm-opt` 加入 `PATH`。C 运行时的编译目标是 `wasm32-wasi`。使用 Zig 时，将 `zig` 加入 `PATH`。使用 Clang 时，安装 WASI SDK 并将其 `bin` 目录加入 `PATH`，以便构建时找到 SDK 提供的 `clang` 和 `wasm-ld`。

### 构建并运行脚本

先构建编译器、运行时和宿主。

```sh
dotnet build
```

将下面的脚本保存为 `tmp/Combat.cs`。如果 `tmp/` 目录不存在，请先创建该目录。

```csharp
public static class Combat
{
    public static int Damage(int attack, int armor) =>
        attack > armor ? attack - armor : 0;
}
```

第一条命令编译脚本，并将 `Combat.Damage` 导出为 `hit`。第二条命令通过宿主调用 `hit`，传入攻击力 `25` 和护甲值 `10`。

```sh
dotnet run --no-build -- --export Combat.Damage=hit tmp/Combat.cs
dotnet run --project runtime --no-build -- tmp/Combat.wasm hit 25 10
```

宿主输出的伤害值为 `15`。编译器会在源文件所在目录生成三个文件。

| 文件 | 用途 |
| --- | --- |
| `Combat.wasm` | 内嵌模块清单的可执行模块，供宿主加载。 |
| `Combat.json` | 便于查阅的模块清单副本，包含类型布局和依赖关系。 |
| `Combat.ref.dll` | 引用程序集，供其他脚本在编译时引用该模块。 |

## 工作原理

[前端](frontend/)使用 Roslyn 解析 C# 源码并进行类型检查，随后计算字段布局。[后端](backend/)生成 WebAssembly 文本格式（WAT）的代码，再通过 Binaryen 将其汇编为二进制模块并进行优化。

加载时，[宿主](runtime/)解析脚本模块之间的导入关系，并将各模块链接到 [C 运行时](runtime/synmer.c)。宿主为各模块的类型分配全局类型 ID，并构建共享的 WebAssembly 函数表，用于虚方法和接口方法的动态分派。

游戏脚本和 MOD 共享同一块线性内存和同一个堆。垃圾回收器采用非移动式标记清扫算法管理堆内存。MOD 之间的相互隔离不在设计范围内。

编译器将字段偏移量、类型大小和对齐要求写入模块清单。供 C++ 直接访问脚本数据的 API 是后续引擎集成计划的一部分。

## 运行单元测试

按照[快速开始](#快速开始)中的说明配置好构建工具后，在仓库根目录运行完整的 xUnit 测试套件。测试会使用当前源码构建的编译器和宿主来编译和执行脚本。

```sh
dotnet test tests/SynmerScript.Tests.csproj
```

使用 `--filter` 可以只运行指定的测试类或测试方法。

```sh
# 运行 GcTests 中的所有垃圾回收测试
dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~GcTests"

# 分别在开启和关闭脚本优化的情况下运行 CallsAndCopies
dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~ExecutionTests.CallsAndCopies"
```

## 延伸阅读

更多细节请参阅[编译器与构建选项](docs/agent_docs/compiler.md)、[运行时与宿主](docs/agent_docs/runtime.md)、[内存模型](docs/agent_docs/memory-model.md)和[测试覆盖范围](docs/agent_docs/tests.md)。
