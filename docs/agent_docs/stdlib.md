# SynmerScript 标准库与内建 API 实现索引

[语言子集](language-subset.md) · [编译与发布](compiler.md#泛型编译与发布) · [运行时链接](runtime.md#模块链接)

脚本可用的通用 API 分两类。[Optional.cs](../../stdlib/Optional.cs) 等脚本库需要显式加入编译或引用。部分 `System` 成员由编译器识别，脚本可以直接使用。[编译器](../../frontend/Compiler.cs) 通过 .NET 8 的 `System.Runtime` 和 `System.Memory` 引用程序集让 Roslyn 解析符号和签名。能解析的成员仍须通过脚本子集检查，并有对应的代码生成路径。

## 从脚本 API 查实现

| 脚本可用的内容 | 编译和执行方式 | 实现位置 |
|---|---|---|
| `SynmerScript.Optional<T>`，其中 `T : struct` | 普通脚本 C# 只读结构体。构造器、`HasValue` 字段、`Value` 属性、`ValueOr` 和 `TryGetValue` 都在源码中定义。空值读取 `Value` 会因 switch 表达式未匹配而 trap | [Optional.cs](../../stdlib/Optional.cs) · [使用契约](language-subset.md#标准库可选值) |
| 标量常量字段，如 `int.MaxValue`、`float.NaN` | Roslyn 提供常量值，前端检查声明类型及表达式。方法体可直接生成 Wasm 常量，静态字段初值可编码进清单的 `data` | [Constants.cs](../../frontend/Constants.cs) · [Expressions.cs](../../backend/Expressions.cs) · [Numeric.cs](../../backend/Numeric.cs) · [Layout.cs](../../frontend/Layout.cs) |
| `System.MathF`、`System.MidpointRounding` | 常量由前端展开。函数按签名和实参生成 Wasm 指令或调用 `synmer.wasm` 中的数学库，详见 [MathF](#mathf) | [MathF.cs](../../backend/MathF.cs) · [mathf.c](../../stdlib/mathf.c) · [运行时构建](../../runtime/SynmerScript.Host.csproj) |
| `System.Runtime.CompilerServices.InlineArrayAttribute` | 编译期布局标记。对单字段结构体计算长度、步长和总大小，元素不能含托管引用。下标检查和地址计算由后端生成 | [Compiler.cs](../../frontend/Compiler.cs) · [Layout.cs](../../frontend/Layout.cs) · [Storage.cs](../../backend/Storage.cs) |
| `Span<T>`、`ReadOnlySpan<T>` | 编译器识别的视图。支持来自内联数组或已有视图的转换、`default`、`Length`、`int` 下标和按值 `foreach`。后端生成内存访问、越界 trap 和循环 | [Storage.cs](../../backend/Storage.cs) · [Expressions.cs](../../backend/Expressions.cs) · [Statements.cs](../../backend/Statements.cs) |
| `System.Action`、`Func`、`Predicate`、`Comparison`、`Converter` 的受支持签名 | 框架提供委托声明。前端登记具体类型，后端与用户声明的委托共用节点布局、调用和多播操作 | [Compiler.cs 的 FrameworkDelegate](../../frontend/Compiler.cs) · [Generics.cs](../../frontend/Generics.cs) · [委托与事件](language-subset.md#委托与事件) |

## MathF

脚本可用 [.NET 8 的 System.MathF](https://github.com/dotnet/runtime/blob/v8.0.20/src/libraries/System.Runtime/ref/System.Runtime.cs#L4193-L4242) 的 3 个常量和 44 个方法签名。直接调用和方法组共用同一套映射。实参按源码顺序求值，再按形参位置传递。

```csharp
using System;

public static class Rotation
{
    public static float Vertical(float degrees, float radius)
    {
        var (sin, _) = MathF.SinCos(degrees * (MathF.PI / 180f));
        return MathF.Round(radius * sin, 2, MidpointRounding.AwayFromZero);
    }
}
```

| API | 生成方式与数值契约 |
|---|---|
| `E`、`PI`、`Tau` | 取引用程序集中的单精度常量，可用于常量表达式和静态字段初值 |
| `Sqrt`、`Abs`、`Floor`、`Ceiling`、`Truncate`、`Round(float)` | 依次生成 `f32.sqrt`、`f32.abs`、`f32.floor`、`f32.ceil`、`f32.trunc`、`f32.nearest`。单参数舍入时中点取偶 |
| `Min`、`Max`、`CopySign` | `f32.min`、`f32.max`、`f32.copysign` |
| `ReciprocalEstimate`、`ReciprocalSqrtEstimate` | 分别计算 `1f / x`、`1f / MathF.Sqrt(x)`。硬件估计指令的误差和次正规数处理可能与 Wasm 有差异 |
| `Round(float, int)`、`Round(float, MidpointRounding)`、`Round(float, int, MidpointRounding)` | 位数和模式为编译期常量时生成 Wasm 指令，动态参数和方法组调用 `math.round_digits_mode`。按单精度缩放，位数为 0 至 6，模式为 `ToEven`、`AwayFromZero`、`ToZero`、`ToNegativeInfinity`、`ToPositiveInfinity`。默认取 0 位和 `ToEven`。非法参数触发 trap |
| `Sign`、`MinMagnitude`、`MaxMagnitude` | Wasm 比较、符号位判断和选择指令。`Sign` 返回 `int`，输入 NaN 时 trap。绝对值相同时，最小值优先取负号，最大值优先取正号 |
| `BitIncrement`、`BitDecrement`、`ILogB` | 用 Wasm 指令重解释单精度位模式。相邻浮点数按符号调整整数编码，单独处理零、无穷和 NaN。`ILogB` 用指数位和 `i32.clz` 计算指数，零返回 `int.MinValue`，NaN 和无穷返回 `int.MaxValue` |
| `ScaleB`、`IEEERemainder`、`FusedMultiplyAdd` | 调用 C 数学库。融合乘加由 `fmaf` 完成一次舍入 |
| `Exp`、`Log(float)`、`Log(float, float)`、`Log2`、`Log10`、`Pow`、`Cbrt` | C 数学库。指定底数的对数先处理 NaN 和特殊底数，再计算两个自然对数之商 |
| `Sin`、`Cos`、`Tan`、`Asin`、`Acos`、`Atan`、`Atan2`、`SinCos`、`Sinh`、`Cosh`、`Tanh`、`Asinh`、`Acosh`、`Atanh` | C 数学库。`Atan2(y, x)` 先传纵坐标。`SinCos` 使用 `sincosf` 一次计算两个分量 |

`SinCos` 返回[值元组](language-subset.md#值元组) `(float Sin, float Cos)`。按元素顺序计算的字段偏移为 0 和 4，整个值大小 8 字节、对齐 4 字节。C 函数用一个 `i64` 传回两个分量的位模式，直接调用和方法组适配函数都按元组对齐写入调用方提供的结果区。宿主入口遵循聚合值限制，脚本可分别导出标量分量。

同一运行时的脚本共用一个 `synmer.wasm` 实例。C 数学函数由宿主在加载时绑定，执行时由脚本直接调用 Wasm 函数。不同平台数学库的末位舍入和 NaN 位模式可能不同。`SinCos` 对大角度使用 C 库的参数归约，余弦分量与某些平台的 .NET 8 实现可能有明显差异。执行期 trap 遵循[运行时生命周期](runtime.md#失败与生命周期)。

## 同一 API 的不同执行路径

### 脚本泛型库

以 `new Optional<int>(x).ValueOr(0)` 为例，方法体的位置取决于[泛型实例的来源](../../frontend/Generics.cs)。

| 库的提供方式 | 方法体所在模块 | 使用方如何调用 |
|---|---|---|
| 将 `stdlib/Optional.cs` 与脚本一起编译 | 使用方 | 本模块直接调用。类型归当前模块所有 |
| 用 `--library --publish-source` 发布 `Std`，使用方引用 `Std.ref.dll` 和配套文件，库未导出该实例 | 使用方按源码特化 | 本模块直接调用。类型定义归 `Std`，清单仍声明依赖，加载时需要 `Std.wasm` |
| 用 `--library --instantiate 'SynmerScript.Optional<int>'` 发布 `Std`，使用方引用该库 | `Std.wasm` | [后端](../../backend/WasmModule.cs) 从 `synmer:Std` 导入清单 `links` 对应的 `link_N` 函数 |

已发布的封闭实例优先于源码特化。跨模块交换该类型时，各方应引用同一份定义。把相同源码分别编入不同模块会产生不同的类型身份。

### 视图与存储

内联数组直接占用 `length × stride` 字节。视图只保存三个 32 位量，依次为数据地址、元素数和所有者引用。偏移 8 的所有者引用参与 GC 根扫描，使指向对象内部的地址在视图有效期内保持可用。视图限局部变量和同步按值参数，元素不能含托管引用。

### 委托与事件

| 操作 | 实现分工 |
|---|---|
| 创建与绑定 | [Delegates.cs](../../backend/Delegates.cs) 生成节点分配和写入代码，调用 `synmer.ss_alloc`。节点含目标引用、函数表索引和下一节点引用。[VirtualTables.cs](../../runtime/VirtualTables.cs) 在加载期解析回调并装配共享函数表 |
| 方法组与调用 | 后端生成适配函数和调用列表遍历代码，用 `call_indirect` 执行各项。例如 `Func<float, float> f = MathF.Sqrt` 对应的适配函数执行 `f32.sqrt`，换成 `MathF.Sin` 则调用 `math.sinf` |
| 多播运算 | `+`、`-`、`==` 分别调用 `synmer` 下的 `ss_delegate_combine`、`ss_delegate_remove`、`ss_delegate_equal`，`!=` 对相等结果取反。列表算法由 [synmer.c](../../runtime/synmer.c) 实现并编译到 `synmer.wasm` |
| 事件订阅与取消 | [FunctionEmitter.cs](../../backend/FunctionEmitter.cs) 为字段式事件生成复用多播运算的访问器。自定义 `add` 和 `remove` 执行脚本代码 |

## 从 Wasm 导入判断实现归属

| 导入模块 | 提供者和用途 |
|---|---|
| `math` | `synmer.wasm` 导出的数学函数。宿主按名称解析，主模块和依赖可以导入同一个函数，见 [RT-305](runtime.md#模块链接) |
| `synmer` | [C 运行时模块](../../runtime/SynmerScript.Host.csproj)的导出。除多播运算外，脚本生成代码可用 `ss_alloc` 分配对象、`ss_push / ss_pop` 管理影子栈、`ss_is / ss_vtable / ss_interface` 查询类型和派发信息，宿主入口包装使用 `ss_root_get / ss_root_set` 处理句柄 |
| `synmer:模块名` | 已声明依赖的脚本模块提供的链接函数和全局量，标准库与普通脚本库共用这套机制 |
| `env` | 宿主装配的共享内存、函数表、静态区基址、类型编号和回调索引等资源 |

用 `--wat` 查看[后端交给 Binaryen 的文本](../../frontend/Program.cs)，结合[导入声明](../../backend/WasmModule.cs)和[宿主绑定](../../runtime/Runtime.cs)可定位实现。常量、布局、直接指令和本模块生成的函数都可能没有对应的函数导入。反过来，看到 `ss_push` 等导入只说明生成代码需要运行时支持，脚本没有直接调用这些函数的公共 API。
