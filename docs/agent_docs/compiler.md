# SynmerScript 后端特性与构建

[前端语言子集](language-subset.md) · [运行时特性与宿主](runtime.md) · [内存模型](memory-model.md) · [测试对照](tests.md#后端)

后端将 Roslyn 绑定的 `IOperation` 转成 WAT，再调用 Binaryen 生成 wasm32 二进制。每个 `BE-xxx` 标识一条可单独核对的契约。已支持项按可观察结果判断，有限支持项同时列出有效输入与边界，未支持项不应作为可用能力。已知缺陷列出期望值与当前值，便于区分回归和修复。

## MSBuild 构建

在项目根目录使用 .NET SDK 构建，目标框架为 `net8.0`，SDK 选择见 [global.json](../../global.json)。运行编译器和宿主需要 .NET 8 运行时。NuGet 还原 Roslyn 4.14.0 和 Wasmtime 34.0.2。项目构建与编译用户脚本是两个步骤。

| 命令 | 作用与产物 |
|---|---|
| `dotnet build -t:Bootstrap` | Windows x64 可选。按需下载 Binaryen 123 和 [Zig 0.13.0](https://ziglang.org/download/index.json)，核对压缩包 SHA-256 后解压到 `.tools/`。已存在的可执行文件会复用。其他平台自行提供工具 |
| `dotnet build` | 默认 Debug，构建编译器、C 运行时、本地宿主。编译器输出在 `bin/Debug/net8.0/`，含 `refs/System.Runtime.dll` 和 `refs/System.Memory.dll`。宿主输出在 `runtime/bin/Debug/net8.0/`，含 `synmer.wasm` |
| `dotnet build -c Release` | 构建 Release。两处输出目录中的 Debug 换成 Release。C 编译选项和脚本优化级别独立于 .NET 配置 |
| `dotnet build -t:BuildRuntime` | 单独生成 `runtime/synmer.wasm`。按 C 源码、宿主项目文件、编译器选择记录和可定位的编译器文件判断是否需要重编。追加 `-p:RuntimeOutputPath=文件路径` 可另存一份 |
| `dotnet build -p:WasmCompiler=路径` | 显式指定 Zig 或 Clang 可执行文件的绝对路径。默认按项目内 Windows Zig、PATH 的 Zig、PATH 的 Clang 与 wasm-ld 顺序选择。Zig 使用 `cc -target wasm32-freestanding`，Clang 使用 `--target=wasm32-unknown-unknown` |
| `dotnet clean` | 清理当前配置的托管产物、引用副本和共享的 `runtime/synmer.wasm` 及编译器选择记录。保留下载的工具和用户生成的脚本模块 |

构建定义见 [SynmerScript.csproj](../../SynmerScript.csproj)、[Tools.targets](../../build/Tools.targets) 和 [SynmerScript.Host.csproj](../../runtime/SynmerScript.Host.csproj)。`wasm-opt` 在编译脚本时启动。命令示例假设源码中已有唯一的公开方法 `Game.Score.Sum`。

```text
dotnet bin/Debug/net8.0/SynmerScript.dll -o Game.wasm --export Game.Score.Sum=Sum --wat Game.cs
```

## 产物与模块格式

对应 [Program.cs](../../frontend/Program.cs)、[WasmModule.cs](../../backend/WasmModule.cs) 和 [Binaryen.cs](../../backend/Binaryen.cs)。观察生成结构时使用优化前的 `.wat` 和 `.json`。执行结果可分别使用默认优化和 `--no-opt` 核对，优化后的局部变量名、未使用导入和函数数量可能变化。

| 编号 | 特性 | 状态 | 产物或失败条件 |
|---|---|---|---|
| BE-101 | 输入输出命名 | 已支持 | 一个或多个 `.cs` 生成一个模块。默认取首个文件改后缀，`-o` 要求 `.wasm`，文件名去后缀为程序集名与模块名。空输入、未知参数、缺参数值均失败 |
| BE-102 | 编译产物 | 已支持 | 成功时写同名 `.wasm`、`.ref.dll` 和 `.json`，`--wat` 额外保存 UTF-8 WAT。编译器成功返回 0，处理到的编译错误返回 1 并写标准错误 |
| BE-103 | Binaryen 调用 | 已支持 | `--wasm-opt` 指定工具，默认先找项目内 Windows 版本，再查 PATH。输入为 WAT，开启 bulk memory 与符号扩展。默认 `-O2`，`--no-opt` 用 `-O0`。工具缺失或返回失败导致编译失败 |
| BE-104 | 目标与内存 | 有限支持 | 单一 wasm32 模块，WAT 导入至少 2 页的 `env.memory`。静态数据由宿主装载。没有 wasm64、多内存或共享线程目标 |
| BE-105 | 自定义节 | 已支持 | Binaryen 编码后追加名为 `synmer` 的自定义节，节名之后的负载与外部 JSON 逐字节相同。长度为无符号 LEB128 |
| BE-106 | 清单身份 | 已支持 | 声明泛型、发布源码或引用 ABI 4 模块时生成 `abi=4`。其他情况下，声明接口或引用 ABI 3 模块时生成 `abi=3`，其余模块生成 `abi=2`。`module` 为本模块名，`referenceSha256` 对应引用程序集。`dependencies` 逐个记录显式引用的模块名和其完整清单 SHA-256 |
| BE-107 | 类型清单 | 已支持 | `types` 的局部 ID 从 1 连续分配，基类和所实现的接口先于实现类。保留名称、元数据名、种类、枚举底层类型和布局。`layout.fields` 只列本层声明，`size/alignment/references` 覆盖完整实例。`statics` 单列模块静态区 |
| BE-108 | 初值与根表拼接 | 已支持 | `data` 为 Base64。前 `statics.size` 字节是静态初值。非空帧根表从 4 字节对齐位置开始，每项为小端 32 位相对偏移。空表使用地址 0 |
| BE-109 | 运行时导入 | 有限支持 | 按需生成 `synmer.ss_alloc/ss_push/ss_pop/ss_root_get/ss_root_set/ss_is/ss_vtable/ss_interface` 、`math.sinf/cosf` 和 `env.functions`。清单中的脚本链接符号与宿主入口分开记录 |
| BE-110 | 其他输出目标 | 未支持 | 无可执行的托管 IL 实现、原生代码、源码调试映射或自动生成的 C++ 类型绑定。引用程序集仅供编译期绑定 |

## 泛型编译与发布

[Generics.cs](../../frontend/Generics.cs) 从非泛型声明、方法体、字段初值和 `--instantiate` 指定的实例开始，递归收集封闭类型和泛型调用。类型实参按 Roslyn 绑定结果替换，保留推断出的实参和原定义选择的重载。每个封闭类型生成自身布局、静态区和全部非泛型方法，泛型方法按用到的实参生成。相同实例只处理一次。实例化队列的依赖深度上限为 128。每个模块最多在本地生成 16,384 个封闭泛型类型和泛型方法实例（合计），持续扩大的递归和过长的类型标识会触发编译错误。

例如，以下两个文件分别构建库和使用方。

```csharp
// Core.cs
namespace Api;
public class Box<T> {
    public T Value;
    public Box(T value) { Value = value; }
}
public static class Util {
    public static T Id<T>(T value) => value;
}
```

```csharp
// Game.cs
using Api;
public static class Game {
    public static int Run() => Util.Id(new Box<int>(42).Value);
}
```

```powershell
dotnet bin/Debug/net8.0/SynmerScript.dll Core.cs --library --instantiate 'Api.Box<int>' --instantiate 'Api.Util.Id<int>'
dotnet bin/Debug/net8.0/SynmerScript.dll Game.cs --reference Core.ref.dll --export Game.Run=run
dotnet runtime/bin/Debug/net8.0/SynmerScript.Host.dll --dependency Core.wasm Game.wasm run
```

上例输出 `42`。库作者可以选择以下发布方式。

| 选项 | 构建及分发行为 |
|---|---|
| `--library` | 自动发布本次构建已生成的可见实例，包括公开 API 签名中用到的封闭类型。开发者需要同名的 `.ref.dll` 和 `.json`，运行时仅需要对应的 Wasm 模块 |
| `--library --instantiate 'Api.Box<int>'` | 即使本模块没有使用，也生成指定封闭类型。可重复指定，泛型方法用 `'Api.Util.Id<int>'`。要求唯一、可见并满足约束。类型的泛型方法需要单独指定实参，如 `'Api.Box<int>.Pick<long>'`（假设该类型声明了 `Pick<U>`） |
| `--library --publish-source` | 另写 `Core.sources.json`，内容为**本模块全部输入文件的完整源码**，含注释和私有实现。只想公开部分代码时，可将这些定义放入独立模块。清单记录 `sourceSha256`。源码包放在配套引用旁自动加载，摘要不匹配时拒绝编译。只分发预编译实例时省略该文件 |

两个发布选项可同时使用。编译器先按模块名的序数顺序查找依赖中已导出的实例，再尝试用源码生成。源码按原模块名称和原依赖集绑定，私有辅助函数可以在使用方生成，字段仍属于原类型。缺少可用实例和定义源码时报告 `Missing generic source or exported instance`。主机入口仍需 `--export` 显式选择。

ABI 4 的 `types[].generic` 记录 `key`、声明文本的 SHA-256 摘要 `definition`、可导入标记 `exported` 和可选的 `statics`（布局及初值）。类型标识由定义模块、元数据名和递归限定的实参组成，忽略引用可空标注。泛型成员的链接键包含封闭声明类型、原始文档成员 ID 和方法实参。编译器可以在多个 Wasm 文件中各自生成普通方法体，加载器负责[合并类型与静态状态](runtime.md#模块链接)。

## 存储与 GC 安全点

对应 [FunctionEmitter.cs](../../backend/FunctionEmitter.cs)、[Storage.cs](../../backend/Storage.cs) 和 [Expressions.cs](../../backend/Expressions.cs)。

| 编号 | 特性 | 状态 | 生成规则与可观察结果 |
|---|---|---|---|
| BE-201 | 值表示 | 已支持 | 布尔和至多 32 位的整数使用 `i32`，64 位整数用 `i64`，浮点用 `f32/f64`。枚举按底层类型。类引用、接口引用和聚合值地址为 `i32` |
| BE-202 | 标量存取 | 已支持 | 不取址的标量优先用 Wasm local。窄字段用 8/16 位存储，读取有符号值时符号扩展，布尔和无符号值零扩展 |
| BE-203 | 聚合值复制 | 已支持 | 结构体、内联数组和视图的按值读取与赋值使用独立存储和 `memory.copy`。`default` 用 `memory.fill` 清零。复制引用槽保留对象身份 |
| BE-204 | 帧建立与退出 | 已支持 | 有帧数据才调用 `ss_push`，正常返回在统一出口调用 `ss_pop`。返回标量先保存结果，结构体先写调用方结果区。trap 交由宿主终止运行时 |
| BE-205 | 帧大小与对齐 | 有限支持 | 每个方法静态分配参数副本、局部量和临时槽，按类型对齐。帧数据超过 16 MiB 编译失败。运行时另计帧头、补齐和调用深度 |
| BE-206 | 根槽 | 已支持 | 引用参数副本、引用局部量和含引用的内嵌值按偏移登记。后续实参可能分配对象时，先把仍需使用的接收者和引用结果放进受追踪槽 |
| BE-207 | 根清理 | 有限支持 | 完整表达式结束清理临时根，条件先保存值再清根。离开块、循环、分支时清理相应局部根。无基于最后一次使用的提前释放保证 |
| BE-208 | 字段取址与空值 | 已支持 | 普通静态字段使用所属模块的 `static_base` 加偏移，泛型静态字段使用封闭类型的 `generic_static_N` 加偏移。类实例先判空，空引用解引用 trap。嵌套值字段沿原存储累加偏移 |
| BE-209 | 视图表示 | 有限支持 | 12 字节，偏移 0、4、8 依次为起点、长度和所属对象引用。只有最后一槽参与扫描。栈和静态区的所有者为 0，复制视图保持别名 |
| BE-210 | 下标访问 | 有限支持 | 内联数组取固定长度，视图读取长度槽。基址与 `int` 下标各求值一次，无符号比较同时拒绝负值和越界，合法地址为起点加下标乘元素步长 |
| BE-211 | 动态存储表示 | 未支持 | 无可变长数组、字符串、装箱对象和捕获环境的分配或扫描代码 |

## 表达式、调用与控制流

对应 [Calls.cs](../../backend/Calls.cs)、[Statements.cs](../../backend/Statements.cs)、[Patterns.cs](../../backend/Patterns.cs) 和 [Expressions.cs](../../backend/Expressions.cs)。

| 编号 | 特性 | 状态 | 生成规则与可观察结果 |
|---|---|---|---|
| BE-301 | 普通方法 ABI | 已支持 | 先传可选的实例接收者，再传可选的结构体结果地址，最后传声明顺序参数。标量和托管引用直接返回，`void` 无结果 |
| BE-302 | 实参顺序 | 已支持 | 接收者先求值，实参按源码顺序各求值一次，再按形参序号排列。可选实参由已绑定的默认值补齐。扩展方法按静态方法调用，接收者作为第一个实参 |
| BE-303 | 借用参数 | 有限支持 | `ref`、`in`、`out`、`ref readonly` 传值类型存储地址。别名可观察到同一位置的写入。只读参数接收右值时分配临时存储，`out var` 建槽，`out _` 提供丢弃槽 |
| BE-304 | 对象构造 | 已支持 | 先求构造实参。类经 `ss_alloc` 按最终类型分配并保护。`this(...)` 委托给同类构造器，每层仅在调用基类前执行一次本层字段初值，基类构造完成后执行本层构造器体。构造期间的虚调用按最终类型派发。结构体取得清零结果区。显式构造器沿 `this(...)` 链在最内层显式构造器体之前执行一次字段初值，隐式无参构造保持全零。对象初始化器在构造结束后按源码顺序赋值 |
| BE-305 | 属性与索引器 | 有限支持 | `get`、`set` 和 `init` 访问器作为方法调用。复合写入只捕获一次接收者及下标实参，先读后写。按值结构体下标分别传给两个访问器，赋值表达式的结构体结果独立于 setter 的参数副本 |
| BE-306 | 赋值与自增减 | 已支持 | 可写地址只求一次。前缀返回新值，后缀保留旧值，复合赋值按目标宽度写回。丢弃赋值仍执行右侧副作用 |
| BE-307 | 引用相等 | 有限支持 | 类型兼容的引用比较和判空按偏移执行 `i32.eq/ne`。跳过 Roslyn 为引用比较插入的隐式 `object` 转换。值类型装箱比较被拒绝 |
| BE-308 | 只读接收者 | 有限支持 | `in` 和 `ref readonly` 参数、只读实例及只读引用位置调用可变结构体方法时使用副本。可写位置传原地址，构造器特例见下一行 |
| BE-309 | 构造器内的只读字段 | 已知缺陷 | 实例构造器对其他对象的 `readonly` 或 `static readonly` 结构体字段调用可变方法，可能传入原地址。字段计数从 0 自增时 C# 期望原字段仍为 0，当前可变为 1 |
| BE-310 | 短路与条件表达式 | 已支持 | 短路与、短路或、按值 `?:` 仅执行选中路径。`??` 和 `??=` 只在左侧为空时计算右侧，`??=` 的写回也在该分支内。未选分支的副作用和执行期 trap 不发生 |
| BE-311 | 条件与循环 | 已支持 | `if/else`、`while`、`do…while` 和 `for` 使用结构化块。`continue` 在 `for` 仍执行迭代部分，在后测循环仍检查条件 |
| BE-312 | 嵌套跳转 | 已支持 | `break` 和 `continue` 按 Roslyn 目标标签定位。`switch` 内向外层循环继续时同时清理跳过的分支局部根 |
| BE-313 | 模式与分支 | 有限支持 | `is` 和两种 `switch` 对输入只求值一次，按顺序匹配模式，匹配后才计算 `when`。常量模式可用 NaN 匹配 NaN。无匹配且无兜底分支时，语句退出，表达式触发 trap |
| BE-314 | 内联数组与视图遍历 | 有限支持 | `foreach` 捕获内联数组地址及固定长度或取得视图快照，保活所有者直到退出。按下标依次读取元素，结构体元素复制到循环变量。空视图不迭代 |
| BE-315 | 动态调用与异常 | 有限支持 | 类虚方法、接口方法及相应访问器通过 `call_indirect` 调用。委托调用、异步状态机及异常展开不可用。脚本没有 trap 恢复路径 |

## 数值语义

对应 [Numeric.cs](../../backend/Numeric.cs) 与 [Calls.cs](../../backend/Calls.cs)。常量折叠的例外见 FE-901 至 FE-903。

| 编号 | 特性 | 状态 | 生成规则与可观察结果 |
|---|---|---|---|
| BE-401 | 非受检整数运算 | 已支持 | 加减乘和取负按位宽回绕。缩窄丢弃高位，有符号窄值随后符号扩展，无符号窄值保留低位 |
| BE-402 | 受检 32 位及窄整数运算 | 已支持 | 加减乘扩展到 64 位后检查目标范围。越界 trap。计入自增减、复合赋值及窄枚举写回 |
| BE-403 | 受检 64 位加减 | 已支持 | 有符号按操作数和结果符号检测溢出，无符号检查进位或借位。最小值取负也会 trap |
| BE-404 | 受检 64 位乘法 | 已支持 | 左操作数为零直接通过，非零时检查乘积除回原数是否吻合。溢出或有符号除法本身越界均 trap |
| BE-405 | 除法与余数 | 有限支持 | 整数按符号区分除法和余数，商向零截断。除数为零、`int/long` 最小值除以或模 −1 均 trap，后者对余数显式检查。浮点取余拒绝生成 |
| BE-406 | 比较、位运算和移位 | 已支持 | 关系比较区分有无符号。`>>` 按符号选择，`>>>` 零填充。移位计数取低 5 或 6 位，64 位运算先扩展右实参。按位逻辑运算两侧均求值 |
| BE-407 | 整数转换 | 已支持 | 扩宽按源符号扩展，缩窄按目标宽度截取。`checked` 在丢失信息前判断上下界，包括同宽有符号与无符号互转 |
| BE-408 | 浮点表示与转换 | 已支持 | `f32/f64` 分别运算，区分提升和降精度。整数转浮点按源符号选择指令。覆盖 ±0、无穷大、NaN 以及除零传播 |
| BE-409 | 浮点转整数 | 有限支持 | 非常量要求 `checked`。有限值向零截断，非有限或截断后越界 trap。窄整数另查实际位宽。Roslyn 可折叠的合法常量可直接编码 |
| BE-410 | 数学指令 | 有限支持 | 单参数 `MathF.Sqrt/Abs/Floor/Ceiling/Truncate/Round` 映射到 `f32.sqrt/abs/floor/ceil/trunc/nearest`，中点取偶。其他重载拒绝 |
| BE-411 | 三角函数 | 有限支持 | `MathF.Sin/Cos` 通过 `math.sinf/cosf` 导入，签名为 `f32 → f32`。按基础程序集中的类型符号识别 |
| BE-412 | 自定义数值语义 | 未支持 | 无用户运算符、用户转换、十进制或任意精度数值后端 |

## 模块链接与宿主入口

对应 [WasmModule.cs](../../backend/WasmModule.cs) 和 [HostEntries.cs](../../backend/HostEntries.cs)。下列规则描述编译器生成的接口。宿主如何校验和调用见[运行时模块链接](runtime.md#模块链接)。

| 编号 | 特性 | 状态 | 产物或失败条件 |
|---|---|---|---|
| BE-501 | 脚本库发布 | 已支持 | `--library` 把 `public`、`protected`、`protected internal` 的具体方法、构造器和访问器发布到 `links`，以文档注释成员 ID 区分重载。具体虚方法和非虚接口实现还需要 `link_N` 导出供加载器装配虚表，是否列入 `links` 取决于发布选项和可见性 |
| BE-502 | 跨模块方法调用 | 有限支持 | `--reference` 可重复。按目标程序集和成员 ID 查找链接名，用 `synmer:模块名` 导入，参数沿用内部 ABI。所需链接缺失时编译失败 |
| BE-503 | 全局量与字段 | 已支持 | 本模块从 `env` 导入 `static_base`、`type_N` 和按需提供的 `generic_static_N`，外部从对应模块命名空间导入。按需生成不可变 `i32` 全局量，同一来源与名称复用一个导入 |
| BE-504 | 入口选择 | 有限支持 | `--export 命名空间.类型.方法=别名` 可重复，省略别名使用完整名称。非抽象类构造器使用 `类型.new`。目标须匹配唯一公开普通方法或构造器。重载歧义、空别名、重名及 `link_` 前缀拒绝 |
| BE-505 | 入口元数据 | 已支持 | `entries` 以别名为键，记录 `method/instance/constructor/parameters/result/rootResult/handles`。`handles` 对应实际 Wasm 参数，包含接收者和结果根 |
| BE-506 | 标量入口 | 有限支持 | 布尔只接受 0、1，窄整数和窄枚举按底层范围检查，越界 trap。枚举不检查是否具名。标量按 Wasm 类型直接返回，`void` 无结果 |
| BE-507 | 类和接口的接收者与参数 | 已支持 | 每个对象占一个 `i64` 根句柄。实例接收者放首位。对象须可赋给声明的类或接口。可导出抽象类或接口的公开普通方法，调用时按实际类型派发。仅可空形参允许根中为 0，类型错误或非法空值 trap |
| BE-508 | 构造器与对象结果 | 已支持 | 最后一个参数为预留的空根，已有对象时 trap。构造器先分配并写根再调用构造函数。普通对象返回写入结果根，两种包装器均无直接返回值 |
| BE-509 | 聚合与引用入口 | 未支持 | 宿主不能直接导出结构体实例方法或构造器、按值结构体和视图参数或结果、`ref/in/out/ref readonly` 参数。脚本间调用另按 BE-301 至 BE-303 处理 |
| BE-510 | 直接导出字段或访问器 | 未支持 | `--export` 不能选择字段或属性访问器。脚本可定义公开普通方法封装读写 |

## 虚方法槽位与模块清单

[WasmModule.cs](../../backend/WasmModule.cs) 在发射方法体之前分配槽位。实例类的 `class` 含 `base`、`isAbstract`、`slotCount`、`methods` 和 `interfaces`。根类的 `base` 为 `null`，其余类通过 `{module, id}` 指向定义模块的局部类型。跨模块编译时，引用程序集提供成员绑定，配套清单提供槽号和完整基类布局。修改接口声明后，应重新编译所有依赖该声明的模块并一起部署。

| 字段 | 含义 |
|---|---|
| `slotCount` | 类虚方法的总槽数，含继承槽位。接口段另计。新增虚方法或 `new virtual` 从基类末尾顺序追加，重写沿用被重写方法的槽位 |
| `methods[].method`、`slot` | 本层声明的虚方法成员 ID 和从零开始的槽号。属性的读写访问器各自占槽 |
| `methods[].signature` | 去掉参数名的 Wasm 函数签名，包含接收者、可选的聚合结果地址和各实参 |
| `methods[].function` | 本模块内具体实现的导出名。抽象声明为 `null`，具体派生类须补齐实现 |
| `interfaces[]` | 本层引入或重新实现的接口及其父接口，每个接口只列一次。`interface` 为 `{module, id}`，`targets` 按接口自身的槽号排列 |
| `interfaces[].targets[]` | `null` 元素沿用基类对该成员的显式实现。其余元素在 `slot` 和 `function` 中恰有一项非空。前者是跟随重写的类虚槽，后者是本模块的非虚实现导出名 |

接口类型的 `kind` 为 `interface`，`interfaceMethods` 按从零开始的槽号列出本接口声明的方法和访问器，记录成员 ID、槽号和签名，`function` 为 `null`。继承的成员使用其声明接口的编号及槽号。空接口的数组为空。编译器通过 Roslyn 的 `FindImplementationForInterfaceMember` 绑定实现。公开非虚实现来自引用模块时，编译器从其 `links` 导入函数并为本模块的接口表导出该函数。基类的显式实现通过已有映射继承，保持私有可见性。

非虚方法、构造器和 `base` 调用使用直接 `call`。动态调用捕获接收者，按源码顺序求值实参，再用编译期确定的签名执行 `call_indirect`。类虚调用索引为 `ss_vtable(receiver) + slot`。接口调用按 [IL2CPP 的接口偏移方案](https://unity.com/blog/engine-platform/il2cpp-internals-method-calls)定位实现，索引为 `ss_interface(receiver, declaringInterfaceId) + slot`。两种调用共用 `env.functions`。宿主入口和脚本内部调用遵循相同的派发规则。
