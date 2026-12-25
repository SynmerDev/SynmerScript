# SynmerScript 性能测试与实现对照

[C# 基线实测与热点分析](performance-baseline.md) · [正确性测试](tests.md) · [前端语言子集](language-subset.md) · [后端特性与构建](compiler.md) · [运行时特性与宿主](runtime.md) · [标准库](stdlib.md)

## 运行和定位

[性能测试项目](../../tests/Performance/SynmerScript.Performance.csproj) 是独立的 .NET 8 控制台程序。先满足[构建依赖](compiler.md#msbuild-构建)，再从仓库根目录运行。以下命令依次执行全部用例、列出名称、只测数学库、比较两种三角函数写法、关闭 Binaryen 优化测试舍入。

```text
dotnet run --project tests/Performance -c Release
dotnet run --project tests/Performance -c Release -- --list
dotnet run --project tests/Performance -c Release -- MathCases
dotnet run --project tests/Performance -c Release -- SinCos SinAndCos
dotnet run --project tests/Performance -c Release -- --no-opt Round
```

筛选词按完整名称的子串匹配，忽略大小写，多个词取并集。表中省略类名前缀，如 `RoundDigits` 的完整名称为 `MathCases.RoundDigits`。无匹配项时程序返回非零退出码。筛选只决定列出或测量哪些用例。每次测量都编译并导出完整用例集，保持 Binaryen 可见的调用关系一致。常规 `dotnet test` 独立运行正确性套件。

## 如何读数

[Program.cs](../../tests/Performance/Program.cs) 对每个用例测量两条执行路径。基线是 .NET JIT 编译的 C#，通过预先绑定的 `Func<int, int, float>` 进入。SynmerScript 将相同源码编译成 Wasm，通过 [Runtime.Call](../../runtime/Runtime.cs) 进入。所有入口共享 `new Runtime(wasm, fuel: null)` 创建的运行时，沿用默认内存配置。脚本和 C 运行时模块均关闭 Wasmtime 燃料计量，输出中标明 `fuel off`。默认启用 Binaryen `-O2`，`--no-opt` 只将 Wasm 优化切换为 `-O0`。

| 输出 | 含义 |
|---|---|
| `C# ns/op`、`Wasm ns/op` | 各自 9 批样本的每操作耗时中位数，单位为纳秒 |
| `Wasm/C#` | Wasm 耗时中位数除以 C# 耗时中位数，使用显示前的精度。2.00x 表示耗时是 C# 的两倍，0.80x 表示耗时少 20% |
| `C# [min, max]`、`Wasm [min, max]` | 两端各自 9 批样本中每操作耗时的最小值和最大值 |
| `C# ops`、`Wasm ops` | 各自每批的调用次数乘以 `count`，计时后各自用该数归一化 |
| `checksum` | 首次 Wasm 调用的返回值。计时前与 C# 核对，之后每批结束时检查该端最后一次返回值与该端首次结果一致 |

两端每次调用都传入 `count = 16384` 和 `seed = 1`，仅 `HostCall` 传入 `count = 1`。跨端校验要求结果有限，绝对差不超过 `max(count, |C# 返回值|)` 乘以 0.00001，两个倒数估计用例放宽至 0.001。此检查只用于发现工作负载异常。

两端分别预热，从每批一次调用开始，耗时不足 10 ms 时将调用次数加倍。C# 至少预热 250 ms，给分层 JIT 留出优化时间。随后固定各自的批大小，逐轮交替先测 C# 或先测 Wasm。编译脚本、加载、每例开始前显式回收脚本堆、结果核对和预热均在正式计时区间外。结束时清理临时目录。

每个操作包含循环、输入准备、累加和分摊的入口调用成本。计时期间的自动回收也计入耗时。比较时应固定机器、构建配置、优化选项和筛选词，在相近负载下复跑。先看中位数和波动范围，再对照相同输入的循环基线。耗时没有固定的通过阈值。

## 数学库

[MathCases.cs](../../tests/Performance/MathCases.cs) 覆盖 [MathF 的 44 个方法签名](stdlib.md#mathf)。每个操作处理一个输入。三个输入序列均以 1024 个值为一轮，`SignedLoop`、`PositiveLoop`、`UnitLoop` 只累加对应输入，便于估计循环本身的开销。

| 输入 | 取值范围 | 用途 |
|---|---|---|
| `Signed` | [−3, 5)，步长 1/128 | 正负数、零、舍入中点和常用角度 |
| `Positive` | (0, 8]，步长 1/128 | 开方、倒数、指数提取、对数和幂。`Acosh` 再加 1 |
| `Unit` | [−0.375, 0.625)，步长 1/1024 | `Asin`、`Acos`、`Atanh` 的有效区间 |

### Wasm 指令与舍入

| 契约 | 用例 | 测量内容 |
|---|---|---|
| FE-507、BE-311 | `SignedLoop`、`PositiveLoop`、`UnitLoop` | 三种输入的生成和单精度累加 |
| FE-701、BE-410 | `Abs`、`Sqrt`、`Floor`、`Ceiling`、`Truncate`、`Round` | 单操作数指令，单参数 `Round` 中点取偶 |
| FE-701、BE-410 | `Min`、`Max`、`CopySign` | 双操作数指令。前两项与 −1.25 比较，后一项把输入的符号传给 1.25 |
| FE-701、BE-410 | `Sign`、`MinMagnitude`、`MaxMagnitude` | 正负判断、绝对值比较和同幅值时的符号选择 |
| FE-701、BE-410 | `BitIncrement`、`BitDecrement`、`ILogB` | 相邻浮点数与指数提取，`ILogB` 使用正规正数 |
| FE-701、BE-410 | `ReciprocalEstimate`、`ReciprocalSqrtEstimate` | 单精度除法及先开方再取倒数 |
| FE-701、BE-410、BE-411、RT-305 | `RoundDigits`、`RoundDigitsDynamic` | 常量与运行时传入的 1 位小数，默认中点取偶 |
| FE-701、BE-410、BE-411、RT-305 | `RoundMode`、`RoundModeDynamic` | 常量与运行时传入的 `AwayFromZero`，默认 0 位 |
| FE-701、BE-410、BE-411、RT-305 | `RoundDigitsMode`、`RoundDigitsModeDynamic` | 两个参数同时为常量或同时来自运行时，均保留 1 位并使用 `AwayFromZero` |

三组舍入配对中的常量路径由 [MathF.cs](../../backend/MathF.cs) 展开。带 `Dynamic` 后缀的入口用 `seed` 作为位数或转换为枚举，调用 [math.round_digits_mode](../../stdlib/mathf.c)。同组两例的输入和舍入规则相同。

### 数学库调用与组合操作

| 契约 | 用例 | 测量内容 |
|---|---|---|
| FE-701、BE-411、RT-305 | `ScaleB`、`IEEERemainder` | 按 2 的 3 次幂缩放、除以 1.25 的 IEEE 余数 |
| FE-701、BE-411、RT-305 | `FusedMultiplyAdd`、`MultiplyAdd` | 融合乘加与普通乘法加法使用相同系数，舍入次数不同 |
| FE-701、BE-411、RT-305 | `Exp`、`Cbrt`、`Pow` | 自然指数、立方根和 1.5 次幂 |
| FE-701、BE-411、RT-305 | `Log`、`Log2`、`Log10`、`LogBase` | 自然对数、以 2 和 10 为底的对数，以及指定底数为 3 的双参数重载 |
| FE-701、BE-411、RT-305 | `Sin`、`Cos`、`Tan`、`Asin`、`Acos`、`Atan`、`Atan2` | 单个三角函数或反三角函数，`Atan2` 的横坐标固定为 0.75 |
| FE-701、BE-411、RT-305 | `Sinh`、`Cosh`、`Tanh`、`Asinh`、`Acosh`、`Atanh` | 双曲函数及其反函数 |
| FE-701、BE-411、RT-305 | `SinCos`、`SinAndCos`、`SinCosWide`、`SinAndCosWide` | 每次同时取得正弦与余弦并相加。比较元组返回和两次独立调用。`Wide` 将角度放大 4096 倍，观察参数归约的影响 |
| FE-408、FE-701、BE-315、BE-410、BE-411 | `SqrtDelegate`、`SinDelegate` | 每次进入脚本时在循环前绑定一次方法组，分别与 `Sqrt`、`Sin` 直接调用对照，观察两类数学实现的间接调用成本 |

## 脚本执行热点

[ScriptCases.cs](../../tests/Performance/ScriptCases.cs) 中的派发与分配用例均累加 `(i + seed) & 255`。结构体和遍历用例共同使用一个含 64 个 `int` 的 256 字节内联数组，按每个读取的元素计一次操作。

| 契约 | 用例 | 测量内容 |
|---|---|---|
| BE-506、RT-103、RT-105 | `HostCall` | 每次操作调用一次标量入口，包含查找、参数转换、Wasm 调用和结果返回。宿主复用参数数组 |
| FE-507、BE-311 | `Inline` | 整数循环、加法、掩码与累加的基线 |
| FE-109、FE-321、BE-316 | `GenericStatic` | 封闭泛型循环通过静态抽象接口成员调用结构体实现，与 `Inline` 对照 |
| FE-303、FE-318、BE-301、BE-315、RT-310、RT-311 | `Direct`、`Virtual`、`Interface` | 每次入口构造一个相同类型的对象，逐次通过非虚实例方法、抽象基类或接口调用 |
| FE-408、BE-211、BE-315、RT-314 | `Delegate`、`Closure` | 循环外绑定实例方法组或捕获 `seed`，循环内反复调用 |
| FE-408、BE-304、RT-501、RT-504、RT-505 | `Allocate`、`AllocateClosure` | 每次迭代分别新建对象或捕获环境和委托，再调用一次。与 `Direct`、`Closure` 对照，观察分配和自动回收的合计开销 |
| FE-403、FE-404、BE-301、BE-303 | `StructValue`、`StructIn` | 逐次按值传递或用 `in` 借用同一个数组结构体，读取同一下标 |
| FE-601、FE-602、FE-603、BE-209、BE-210 | `ArrayIndex`、`SpanIndex` | 通过内联数组和 `ReadOnlySpan<int>` 下标读取，含地址计算与边界检查 |
| FE-510、BE-314 | `ArrayForeach`、`SpanForeach` | 对上述两类存储逐轮进行 `foreach`，每轮读取 64 个元素 |
| FE-701、BE-212、BE-411、RT-305 | `Rotate` | 每次用 `MathF.PI` 换算角度，解构 `SinCos` 结果，旋转一个二维点并按值返回结构体，累加两个坐标 |
