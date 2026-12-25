# SynmerScript 前端特性与语言子集

[后端特性与构建](compiler.md) · [运行时特性与宿主](runtime.md) · [内存模型](memory-model.md) · [测试对照](tests.md#前端)

## 1. 范围与判定方式

表中每个 `FE-xxx` 是一条稳定的语言或编译期契约。对应测试可用编号关联多个正常、边界和拒绝场景。有限支持的特性需分别测试允许和禁止的形式。新增条目使用新编号，保留既有编号。已知执行偏差单列在后端表中。

| 阶段 | 判定依据 |
|---|---|
| Roslyn 绑定 | [Compiler.cs](../../frontend/Compiler.cs) 以 C# 12、类库、可空分析开启、确定性编译处理整个模块。基本引用为 .NET 8 的 `System.Runtime` 和 `System.Memory`。语法、类型、重载、可见性和确定赋值错误保留 `CSxxxx` 诊断 |
| 子集检查 | 声明、签名、[布局](../../frontend/Layout.cs)与[常量](../../frontend/Constants.cs)检查失败时通常报告含源路径、行、列的 `SS0001`。命令行参数和引用文件错误可能只有错误消息 |
| 方法体与执行 | 表中表达式、语句和库调用描述完整编译器接受的源码范围。部分限制在后端遍历 `IOperation` 时才检查。未导出的私有方法也参与生成。编译成功后的返回值、内存效果和 trap 分别见 BE、RT 表 |

## 2. 特性支持表

| 图例 | 状态 | 含义 |
|:---:|---|---|
| ✅ | 已支持 | 在其余子集约束内可用 |
| 🟡 | 有限支持 | 仅支持指定形式，具体限制见各行说明 |
| ⬜ | 未支持 | 当前实现不可用 |
| 🚫 | 明确不支持 | 语言设计已将该特性排除在支持范围之外 |

### 2.1 源文件与声明

| 编号 | 特性 | 状态 | 可用写法与边界 |
|---|---|:---:|---|
| FE-101 | 多文件、命名空间 | ✅ | 支持块级和文件范围的 `namespace`，各文件共享模块内的类型 |
| FE-102 | `using` 指令 | ✅ | 支持命名空间导入、类型别名、`using static` 和 `global using`。导入指令不增加可调用的库成员 |
| FE-103 | 访问修饰符、嵌套类型 | ✅ | 按 C# 可见性绑定。`public` 成员需另行选择才能用作宿主入口 |
| FE-104 | 顶级语句 | ⬜ | 将入口写成类或结构体中的普通方法 |
| FE-105 | `partial`、`file` 类型 | ⬜ | 每个类型须在一处完整声明 |
| FE-106 | 脚本项目与扩展 | ⬜ | 只读取命令行指定的源码和引用，不加载用户项目、分析器或源生成器 |
| FE-107 | 预处理指令 | 🟡 | 可用 `#define`、`#if` 等条件编译指令。拒绝 `#nullable` 和 `#pragma warning`，包括 `#nullable enable` |
| FE-108 | 声明特性（Attribute） | 🟡 | 仅识别结构体上的 `System.Runtime.CompilerServices.InlineArrayAttribute`。`[Flags]`、自定义布局和用户特性均不可用 |
| FE-109 | 用户泛型、泛型约束 | 🟡 | 支持泛型类、结构体、无变体接口、无变体委托和普通泛型方法，支持显式实参、方法类型推断与 Roslyn 约束检查。泛型类型内的嵌套类型不可用。方法限制见 FE-110、FE-111，编译规则见[泛型编译与发布](compiler.md#泛型编译与发布) |
| FE-110 | 泛型虚方法 | 🚫 | 虚方法不能声明自己的类型参数。泛型类 `Box<T>` 可以声明使用类类型参数的虚方法，如 `public virtual T Read() => value;` |
| FE-111 | 泛型接口方法 | 🟡 | `static abstract` 方法可以声明自己的类型参数，如 `static abstract U Id<U>(U value);`。实例方法只能使用接口的类型参数，如 `IValue<T>` 中的 `T Read();` |

### 2.2 类型、变量与空值

| 编号 | 特性 | 状态 | 可用写法与边界 |
|---|---|:---:|---|
| FE-201 | 布尔值、整数、浮点数 | ✅ | `bool`，8、16、32、64 位有符号和无符号整数，`float`、`double`。内存宽度见 FE-801，数值生成规则见[后端](compiler.md#数值语义) |
| FE-202 | `enum` | ✅ | 默认底层类型为 `int`，也可指定其他固定宽度整数。支持显式成员值、整数转换和位运算 |
| FE-203 | `char`、`decimal`、`nint`、`nuint` | ⬜ | 使用上列数值类型 |
| FE-204 | `string`、字符串插值、`nameof` | ⬜ | 字符串字面量和 `const string` 也不能作为脚本数据使用 |
| FE-205 | 局部变量、`var`、`default`、`default(T)` | ✅ | 由 Roslyn 推断类型并检查确定赋值。结构体默认值为全零 |
| FE-206 | `const` 字段和局部常量 | 🟡 | 可用受支持类型的常量表达式。即使 Roslyn 已折叠结果，仍检查原表达式的类型和运算 |
| FE-207 | 类和接口引用 `T`、`T?`、`null` | ✅ | 可空标注不影响表示。内建引用比较按对象身份判断。`==` 和 `!=` 可调用重载，`is null` 和 `is not null` 直接判空 |
| FE-208 | C# 可空值类型及相关运算 | 🚫 | 不支持 `int?` 等 `Nullable<T>`、可空值类型转换、运算符提升和 `bool?` 三值逻辑。条件访问也不能产生可空值类型。值缺失用标准库的 [`Optional<T>`](#标准库可选值) 表示 |
| FE-209 | 引用类型空值运算符 | ✅ | 类和接口引用支持 `?.`、`?[]`、`??`、`??=` 和后缀 `!`。条件访问的结果限引用类型或 `void`。`??` 和 `??=` 仅在左侧为空时求值右侧，`??=` 此时才写回 |
| FE-210 | 元组、解构、匿名类型 | 🟡 | 支持两个及以上元素的[值元组](#值元组)，包括混合类型、嵌套、逐元素转换和相等比较。解构限于两个 `float` 分量。匿名类型不可用 |
| FE-211 | `object` 变量、装箱 | ⬜ | 内建引用相等比较中的隐式 `object` 转换由后端单独处理 |
| FE-212 | `typeof`、`sizeof`、反射 | 🟡 | `sizeof` 可用于支持的内建标量类型，结果为 `int` 常量，宽度见 FE-801。`typeof` 和反射不可用 |
| FE-213 | 可空诊断 | ✅ | `CS8600`、`CS8601`、`CS8602`、`CS8603`、`CS8604`、`CS8618`、`CS8625` 提升为错误。解引用可能为空的变量触发 `CS8602` |
| FE-214 | 类型别名与结构相同的值类型 | ✅ | 别名保留原类型身份。布局相同的不同结构体仍是独立类型，隐式互换需要相应的用户定义转换 |
| FE-215 | 类和接口的引用转换与类型判断 | ✅ | 向上转型保留原引用。`a is B` 和 `a is B b` 按实际类的继承链或接口实现判断，空值返回假。`a as B` 不匹配时返回空，`(B)a` 对不兼容的非空对象触发 trap。强制转换保留空引用，仍须遵守可空诊断 |
| FE-216 | `dynamic` | 🚫 | 脚本不能用 `dynamic` 将成员查找或重载解析推迟到运行时 |

#### 值元组

元组可以包含受支持的标量、枚举、结构体、引用、委托和其他元组。字段、参数、返回值和泛型实参均可使用元组。元素名与对应的 `Item1`、`Item2` 等名称指向同一位置，长元组可直接访问 `Item8` 及以后的元素。元素名只参与源码绑定，改名保留布局、泛型实例及静态存储。

```csharp
public static class Sample
{
    static (int Id, (float X, float Y) Position) Read() => (7, (1f, 2f));

    public static bool Check()
    {
        var p = Read();
        var copy = p;
        copy.Position.Item1 += 3f;
        (long Key, (double X, double Y) Point) wide = copy;
        return p.Position.X == 1f && wide == (7L, (4.0, 2.0));
    }
}
```

元组按位置逐元素转换，元素遵循各自的数值、引用或用户定义转换规则。比较 `==` 和 `!=` 时先求完两侧的元素表达式，再按位置短路比较。比较结果必须为 `bool`。包含托管引用的元组受 FE-803 和 FE-806 限制。脚本间可按值传递元组，宿主入口遵循 [BE-509](compiler.md#模块链接与宿主入口)。

推荐使用元组字面量。也支持二至七元 `System.ValueTuple<...>` 的构造函数。底层 `Rest` 字段和 `ValueTuple` 的框架方法不可用。

解构赋值的源和结果均须为 `(float, float)`，目标限局部变量、参数和弃元。其他元组可通过字段读取分量。嵌套解构、`foreach` 解构和隐式调用 `Deconstruct` 不可用。

#### 引用类型的条件访问

`root?.Children?[NextIndex()]?.Visit()` 对每个接收者只求值一次。`root` 或 `Children` 为空时跳过下标计算，索引器返回空时跳过 `Visit()`。短路时，引用结果为 `null`，`void` 调用直接结束。括号会结束当前条件访问链。

后缀 `!` 只影响 Roslyn 对该表达式的可空分析，保留原引用。`(root?.Child)!.Visit()` 在 `root` 或 `Child` 为空时仍会触发 trap。

若 `node.HP` 是 `int`，可写 `node is { } n ? n.HP : 0`。`node?.HP ?? 0` 的中间结果为 `int?`，受 FE-208 限制。

#### 标准库可选值

[`SynmerScript.Optional<T>`](../../stdlib/Optional.cs) 是带有 `where T : struct` 约束的只读结构体。`default(Optional<T>)` 表示空，`new Optional<T>(value)` 表示有值，即使传入的是 `default(T)`。给变量重新赋 `default` 即可清空。

```csharp
using SynmerScript;

public static class Score
{
    public static int Read(bool played)
    {
        Optional<int> score = played ? new Optional<int>(0) : default;
        return score.ValueOr(-1);
    }
}
```

- `HasValue` 为真时，`Value` 返回保存的值。读取空实例的 `Value` 会触发 [trap](runtime.md#失败与生命周期)。
- `TryGetValue(out T result)` 返回是否有值，空时写入 `default(T)`。
- `ValueOr(T fallback)` 在空时返回备用值。调用前会求值实参，需要按需计算时可用 `TryGetValue(out var value)` 分支。

单模块脚本可将 `stdlib/Optional.cs` 与脚本源码一起编译。多个模块共享该类型时，按[泛型库发布流程](compiler.md#泛型编译与发布)构建一次标准库，各模块引用同一份 `Std.ref.dll`。将上例保存为 `tmp/Score.cs` 后，在仓库根目录执行以下命令，传入 `0` 时返回 `-1`，传入 `1` 时返回 `0`。

```powershell
dotnet bin/Debug/net8.0/SynmerScript.dll --library --publish-source -o tmp/Std.wasm stdlib/Optional.cs
dotnet bin/Debug/net8.0/SynmerScript.dll --reference tmp/Std.ref.dll --export Score.Read=read tmp/Score.cs
dotnet runtime/bin/Debug/net8.0/SynmerScript.Host.dll --dependency tmp/Std.wasm tmp/Score.wasm read 0
```

### 2.3 类型成员与构造

| 编号 | 特性 | 状态 | 可用写法与边界 |
|---|---|:---:|---|
| FE-301 | `class`、`sealed class`、`static class` | ✅ | 普通类和密封类可创建实例。静态类用于组织静态成员 |
| FE-302 | `struct`、`readonly struct` | ✅ | 支持实例方法、只读成员、嵌套值字段及托管引用字段 |
| FE-303 | 用户类继承、抽象类 | 🟡 | 脚本类支持跨文件、跨模块单继承、`abstract`、`protected`、`base`、成员隐藏、虚方法和虚属性。可用 `virtual`、`override`、`sealed override`、`new virtual`。不能继承框架类或重写 `System.Object` 成员 |
| FE-304 | `record`、`record struct`、用户 `ref struct` | ⬜ | 使用普通类或结构体 |
| FE-305 | 实例字段和初值 | ✅ | 类和结构体支持实例字段声明处初值。带字段初值的结构体须声明实例构造器，构造规则见 FE-311 |
| FE-306 | `static`、`static readonly` 字段 | 🟡 | 可省略初值，或使用 `default`、常量及由这些值组成的元组字面量，编码见 FE-805。用户结构体 `S` 可写 `static S s = default`，不能写 `static S s = new S()` |
| FE-307 | `readonly` 字段 | ✅ | 实例字段可在声明处赋值，也可在声明类型的实例构造器和 `init` 访问器中通过 `this` 赋值。Roslyn 检查赋值位置。只读结构体字段调用可变成员时的复制规则见 [BE-309](compiler.md#表达式调用与控制流) |
| FE-308 | `required` 成员 | 🟡 | 脚本创建对象时必须初始化所有标记为 `required` 的字段和属性。宿主直接调用导出构造器时没有对象初始化器检查 |
| FE-309 | `volatile` 字段 | ⬜ | 声明会被拒绝 |
| FE-310 | 类构造器、`this` | ✅ | 支持隐式或显式无参构造器、带参构造器和重载，含表达式体 |
| FE-311 | 结构体构造器 | ✅ | 支持带参和显式公开无参构造器。`new S()` 调用显式无参构造器，缺省时得到全零值。`default(S)` 始终为全零 |
| FE-312 | 主构造器、构造器链、静态构造器 | 🟡 | 类和结构体均可用 `: this(...)`，沿构造器链只执行一次本类型的实例字段和自动属性初值。类支持 `: base(...)` 和隐式 `base()`。主构造器和用户静态构造器不可用 |
| FE-313 | 目标类型推断的 `new(...)` | ✅ | 由 Roslyn 推断目标类型并绑定构造器，支持 `C c = new()`、`S s = new(3)` 和 `new() { X = 1 }` 等有明确目标类型的写法 |
| FE-314 | 对象初始化器和结构体 `with` | 🟡 | 支持字段、属性及索引器的简单赋值，包括 `Child = new B { X = 1 }`。`s with { X = 1 }` 先浅复制脚本结构体，再按源码顺序更新副本。不支持 `Child = { X = 1 }` |
| FE-315 | 属性 | 🟡 | 支持自动属性、显式 `get`、`set`、`init`、表达式体、静态和抽象属性。Roslyn 检查访问器可见性及 `init` 赋值位置。派生类可以只重写一个显式访问器。静态自动属性的初值限制见 FE-306 |
| FE-316 | 用户索引器、自定义运算符和转换 | 🟡 | 支持按值返回的索引器、多个下标参数、重载和显式访问器。类和结构体支持 `public static` 一元、二元运算符以及 `implicit`、`explicit` 转换，含 C# 12 允许的 `checked` 重载。运算符和转换也可以显式实现静态抽象接口成员。引用返回不可用 |
| FE-317 | 终结器 | 🚫 | 脚本类型不能声明 `~ClassName()` 终结器 |
| FE-318 | 脚本接口 | 🟡 | 支持非泛型接口、封闭泛型接口、空接口和接口多继承。类可隐式或显式实现多个接口，混用实例和静态抽象成员。公开抽象实例成员包括方法、属性、索引器和事件，访问器支持 `get`、`set`、`init`、`add` 和 `remove`。拒绝框架接口、默认实现、`static virtual` 和普通静态成员 |
| FE-319 | 结构体虚方法 | 🚫 | `struct` 不能声明虚方法或重写基类虚方法。结构体实例方法按静态绑定的目标直接调用 |
| FE-320 | 弱引用 | ⬜ | GC 当前只追踪强引用 |
| FE-321 | 静态抽象接口成员 | ✅ | 脚本接口可声明公开的 `static abstract` 方法、属性、运算符和转换。类和结构体均可隐式或显式实现。结构体实现的所有接口及父接口合计须有静态抽象成员且没有实例成员 |

实例自动属性支持 `{ get; }`、`{ get; set; }` 和 `{ get; init; }`。只读自动属性可以在声明处或声明类型的实例构造器中赋值。实例字段与自动属性的初值按源码顺序执行。结构体带有这类初值时必须声明实例构造器，`default` 仍得到全零值。

下例中，`Id` 由构造器赋值，`Limit` 由对象初始化器指定，`Score` 只能在类内修改。`Run()` 返回 42。

```csharp
public class Player
{
    public int Id { get; }
    public required int Limit { get; init; }
    public int Score { get; private set; } = 10;

    public Player(int id) => Id = id;

    public static int Run()
    {
        var player = new Player(2) { Limit = 30 };
        player.Score += player.Limit;
        return player.Id + player.Score;
    }
}
```

运算符和转换可在当前模块或引用的脚本库中声明，也可定义在泛型类型上。Roslyn 在编译期选择重载，检查配对声明、类型和可见性。下例中 `Run()` 通过隐式转换构造两个值，调用加法重载并写回，再显式转为整数，结果为 42。

```csharp
public struct Distance
{
    int metres;
    public static implicit operator Distance(int n) => new() { metres = n };
    public static explicit operator int(Distance d) => d.metres;
    public static Distance operator +(Distance a, Distance b) => a.metres + b.metres;

    public static int Run()
    {
        Distance total = 40;
        total += 2;
        return (int)total;
    }
}
```

接口可以在其他文件或引用模块中声明。Roslyn 按成员签名绑定重载。显式实现的实例成员通过声明该成员的接口访问，可以与同名的公开方法并存。下例中 `Demo.Run()` 返回 42。

```csharp
public interface IValue { int Value { get; set; } }
public interface ICounter : IValue { int Read(); }
public interface ILabel { int Read(); }

public class Counter : ICounter, ILabel
{
    int value;
    public int Value { get => value; set => this.value = value; }
    public int Read() => value;
    int ILabel.Read() => 2;
}

public static class Demo
{
    public static int Run()
    {
        ICounter counter = new Counter();
        counter.Value = 40;
        return counter.Read() + ((ILabel)counter).Read();
    }
}
```

派生类继承基类的接口实现。`override` 会更新通过该虚方法派发的接口调用。仅用 `new` 隐藏成员时，接口调用仍指向基类实现。派生类在基类列表中再次列出接口时，按该类重新绑定实现。

静态抽象成员通过受约束的类型参数访问。下例中 `Sum<Count>` 使用 `Count` 提供的工厂方法、零值、加法和显式转换，`Run()` 返回 42。显式实现的 `Zero` 通过 `T.Zero` 读取，不能直接写成 `Count.Zero` 或 `IAdd<Count>.Zero`。

```csharp
public interface IAdd<T> where T : IAdd<T>
{
    static abstract T Zero { get; }
    static abstract T From(int n);
    static abstract T operator +(in T a, in T b);
    static abstract explicit operator int(T value);
}

public struct Count : IAdd<Count>
{
    int n;
    static Count IAdd<Count>.Zero => default;
    public static Count From(int n) => new() { n = n };
    public static Count operator +(in Count a, in Count b) => From(a.n + b.n);
    public static explicit operator int(Count value) => value.n;

    static int Sum<T>(int a, int b) where T : IAdd<T>
        => (int)(T.Zero + T.From(a) + T.From(b));
    public static int Run() => Sum<Count>(40, 2);
}
```

结构体保留值语义。`value is IAdd<Count>` 和 `value is IAdd<Count> _` 只检查类型是否实现该接口，跨模块时只需接口声明。把结构体赋给接口变量需要装箱，从接口引用转回结构体需要拆箱，编译器会拒绝这两种转换。对实现该接口的结构体，`value is IAdd<Count> x` 和 `value is IAdd<Count> and var x` 都会绑定接口变量，因此都需要装箱。这些限制也适用于静态字段初值，包括 `(Count)default(IAdd<Count>)`，以及泛型特化后需要将 `??` 左操作数装箱的表达式。

### 2.4 方法、参数与调用

| 编号 | 特性 | 状态 | 可用写法与边界 |
|---|---|:---:|---|
| FE-401 | 静态方法、实例方法、重载、递归 | ✅ | Roslyn 在编译期选择重载。虚方法和接口实例调用按实际对象类型派发，静态抽象成员按封闭类型实参绑定，`base` 调用直接执行绑定的基类实现。递归受栈容量限制，启用燃料计量时还受预算限制 |
| FE-402 | 命名实参、可选参数 | ✅ | 实参按源码顺序求值，再按形参位置传递。可选参数可使用受支持的常量或 `default` |
| FE-403 | 按值传参和返回 | ✅ | 结构体复制值，类、接口和委托复制引用。视图只能按值传入，不能返回 |
| FE-404 | `ref`、`in`、`out` 参数 | 🟡 | 限同步调用中的非视图值类型。支持 `out T x`、`out var x`、`out _`。类、接口和委托不能按引用传参 |
| FE-405 | `scoped` | 🟡 | 可用于已支持的引用参数及按值视图参数，仍须满足 Roslyn 的逃逸检查 |
| FE-406 | `ref` 局部、引用返回、`ref readonly` 参数 | 🟡 | `ref readonly` 参数沿用 FE-404 的值类型及同步调用限制。引用局部、引用返回及按引用选择的条件表达式不可用 |
| FE-407 | `params`、扩展方法、局部函数 | 🟡 | 支持脚本静态类中以 `this` 修饰首个参数的扩展方法，适用普通方法的泛型和参数规则。`params` 和局部函数不可用 |
| FE-408 | 委托、Lambda、匿名方法、闭包、事件 | 🟡 | 支持同步委托、方法组、匿名函数、捕获变量、多播和事件访问器。签名遵循普通方法的参数和返回规则。见[委托与事件](#委托与事件) |
| FE-409 | `__arglist` 变长参数 | 🚫 | 脚本方法不能声明 `__arglist` 参数列表 |
| FE-410 | `async`、`await`、`yield` | ⬜ | 仅支持同步调用 |
| FE-411 | 部分方法、外部方法 | ⬜ | 当前拒绝 `partial` 方法和 `extern` 声明。原生调用限制见 FE-705 |

`ref` 和 `out` 传递原存储的位置。两个形参指向同一变量时，后一次读取能看到前一次写入。`in` 和 `ref readonly` 只读，传入表达式结果时编译器为它准备临时存储。调用目标、实参求值、构造器和属性访问器的生成见 [Calls.cs](../../backend/Calls.cs)。

#### 委托与事件

可声明自定义委托（含封闭泛型），也可使用 `System.Action`、`Func`、`Predicate`、`Comparison` 和 `Converter` 各受支持的签名。委托可存入字段或局部变量、按值传参和返回。支持方法组、显式构造、表达式或语句体 Lambda、`static` Lambda 和 `delegate` 匿名方法。调用可写成 `f(x)` 或 `f.Invoke(x)`。空委托直接调用会触发 trap，`f?.Invoke(x)` 沿用 FE-209 的短路规则。

使用 `var` 时，推断出的委托类型须在支持范围内。例如，`var f = (int x) => x + 1;` 推断为 `Func<int, int>`。需要 Roslyn 合成匿名委托类型的签名（如 `var f = (int x = 3) => x;`）应显式声明委托类型，并在委托声明中指定可选参数的默认值。

实例方法组在创建时绑定接收者。类和接口保留对象引用，结构体实例方法保存接收者的独立副本。若泛型参数 `T` 的接口约束声明了 `static abstract int M()`，则 `Func<int> f = T.M;` 绑定到特化后选定的静态实现。

闭包按变量捕获局部变量和按值参数，也可以捕获类的 `this`。同一变量的多个闭包共享写入，离开声明作用域后仍可访问。循环体内的局部变量和 `foreach` 迭代变量每轮独立，`for` 初始化部分的变量由各轮共享。

委托的 `+` 和 `+=` 按顺序拼接调用列表，`-` 和 `-=` 删除最后一段连续匹配的调用。比较按列表顺序逐项匹配目标和方法。多播调用依次执行所有处理函数，保留最后一个返回值。事件支持实例或静态字段式声明、显式 `add` 和 `remove`、接口和虚访问器。触发期间的订阅变化从下一次触发起生效。静态字段和静态事件初值受 FE-306 限制。

委托变体转换、异步委托调用和 `System.Delegate` 的反射或列表 API 不可用。若 `B` 派生自 `A`，将 `Func<B>` 转为 `Func<A>` 会在编译期报错。这项限制也适用于 `??`、类型测试、模式匹配、方法组签名匹配和重写成员返回值中的委托变体转换。

下例中，`Counter` 返回的闭包在两次触发之间保留累计值。退订时使用同一个委托。`Run()` 返回 42。

```csharp
using System;

public class Score
{
    public event Action<int>? Changed;
    int total;

    Action<int> Counter(int start) => points => { start += points; total = start; };

    public static int Run()
    {
        var score = new Score();
        var add = score.Counter(30);
        score.Changed += add;
        score.Changed?.Invoke(5);
        score.Changed?.Invoke(7);
        score.Changed -= add;
        score.Changed?.Invoke(10);
        return score.total;
    }
}
```

### 2.5 表达式与控制流

| 编号 | 特性 | 状态 | 可用写法与边界 |
|---|---|:---:|---|
| FE-501 | 赋值、复合赋值、前后缀 `++` 和 `--` | ✅ | 适用于可写位置和受支持的内建或重载运算。`items[i++] += f()` 只计算一次下标，执行加法及所需的转换后写回。后缀自增减返回更新前的值 |
| FE-502 | 算术和比较 | 🟡 | 支持内建加减乘除、整数取余、数值比较。浮点 `%` 和 `%=` 不可用 |
| FE-503 | 位运算、移位 | ✅ | 支持按位与、或、异或、取反以及 `<<`、`>>`、`>>>` |
| FE-504 | 逻辑运算和条件表达式 | ✅ | 支持布尔取反 `!`、短路与、短路或和按值 `?:`。自定义类型可配对声明 `operator true` 和 `operator false`，结合按位与、按位或重载实现短路逻辑 |
| FE-505 | `checked`、`unchecked` | ✅ | 支持表达式和语句块。常量错误由编译器报告，运行时检查失败触发 trap |
| FE-506 | 数值转换 | 🟡 | 非常量浮点数转整数须写在 `checked` 上下文中。常量 `(int)1.5f` 可直接折叠 |
| FE-507 | `if/else`、`for`、`while`、`do…while` | ✅ | 条件遵循 C# 布尔规则，支持嵌套循环 |
| FE-508 | `break`、`continue`、`return` | ✅ | `for` 的 `continue` 仍执行迭代部分，`do…while` 的 `continue` 仍检查循环条件 |
| FE-509 | `switch` 语句 | 🟡 | 支持布尔值、整数、枚举、浮点数和脚本引用等输入。支持常量、多标签、`default`、FE-511 所列模式和 `when` 守卫 |
| FE-510 | `foreach` | 🟡 | 可直接按值遍历内联数组、`Span<T>` 和 `ReadOnlySpan<T>`。不能按 `ref` 或 `ref readonly` 遍历 |
| FE-511 | 模式匹配、`switch` 表达式 | 🟡 | 支持常量（含 `null`）、关系、类型、声明、`var` 和 `not`、`and`、`or` 组合模式。空属性模式 `x is { }` 匹配非空值，`x is { } v` 同时绑定变量。带成员条件的属性模式、位置模式和列表模式不可用。`switch` 表达式支持 `_` 和 `when`，按顺序选择第一个匹配且守卫为真的分支。没有匹配时触发 trap |
| FE-512 | `goto` 跳转 | 🚫 | 包括跳转到语句标签的 `goto`、`goto case` 和 `goto default`。可用循环和结构化分支 |
| FE-513 | `throw`、`try/catch/finally` | ⬜ | 可恢复的失败可用返回值和 `out` 参数表示。脚本不能捕获 trap |
| FE-514 | 空语句 | ✅ | 循环体和分支可为空语句 |
| FE-515 | `using` 资源语句、`using var` | ⬜ | `using` 导入指令可以使用 |

实现见 [Expressions.cs](../../backend/Expressions.cs)、[Numeric.cs](../../backend/Numeric.cs)、[Patterns.cs](../../backend/Patterns.cs) 和 [Statements.cs](../../backend/Statements.cs)。

### 2.6 定长存储与集合

| 编号 | 特性 | 状态 | 可用写法与边界 |
|---|---|:---:|---|
| FE-601 | `[InlineArray(N)]` | 🟡 | 一个实例字段、正整数常量长度。元素不能含托管引用。赋值复制整个缓冲区 |
| FE-602 | `Span<T>`、`ReadOnlySpan<T>` | 🟡 | 可从内联数组存储或已有视图取得，支持 `default` 空视图。只作局部变量和同步按值参数 |
| FE-603 | 下标和长度 | 🟡 | 内联数组和视图使用 `int` 下标。视图支持 `.Length`，可写视图支持直接修改元素字段 |
| FE-604 | 视图构造器和其他成员 | ⬜ | `new Span<int>()`、`Span<int>.Empty`、`.IsEmpty` 和 `.Slice(...)` 均不可用 |
| FE-605 | 倒数索引、范围切片、`stackalloc` | ⬜ | 不接受 `items[^1]` 和 `items[1..]`，可用整数下标和循环处理指定区间 |
| FE-606 | 普通数组、集合表达式、集合初始化器 | ⬜ | 包括 `T[]`、`T[,]`、`T[][]` 及 `[1, 2]` |
| FE-607 | 动态容器、LINQ | ⬜ | 框架的 `List<T>`、字典及查询表达式不可用 |

布局计算见 [Layout.cs](../../frontend/Layout.cs)，取址、复制和下标检查见 [Storage.cs](../../backend/Storage.cs)。

### 2.7 基础库和外部能力

各 API 的实现位置、泛型库发布方式和 Wasm 导入来源见[标准库与内建 API 实现索引](stdlib.md)。

| 编号 | 特性 | 状态 | 可用写法与边界 |
|---|---|:---:|---|
| FE-701 | `System.MathF` | ✅ | .NET 8 的 44 个公开方法签名和 `E`、`PI`、`Tau`。支持方法组、`System.MidpointRounding` 五个成员和 `SinCos` 的具名返回值。舍入限制、数值差异及 trap 见 [MathF](stdlib.md#mathf) |
| FE-702 | 标量常量字段 | ✅ | 例如 `int.MaxValue`、`float.NaN`。常量所属类型也须在支持范围内 |
| FE-703 | `System.Math` 和其他通用 .NET API | ⬜ | 例如 `Math.Abs(int)`、`Math.Clamp` 和 `Console.WriteLine`。即使能绑定到成员，后端也只接受已实现的操作 |
| FE-704 | 指针和非托管访问 | 🚫 | 禁止 `unsafe`、裸指针、函数指针、`fixed`、`Unsafe` 和 `MemoryMarshal` |
| FE-705 | 任意原生调用、任意 .NET 程序集引用、运行时代码生成 | 🚫 | 脚本不能通过 `extern` 或 P/Invoke 自行绑定原生函数，也不能在运行时生成代码。`--reference` 要求配套的脚本接口与清单 |
| FE-706 | `lock` | ⬜ | 本地宿主当前以单线程同步方式运行脚本 |
| FE-707 | 脚本自行创建操作系统线程 | 🚫 | 宿主并发调用与重入的限制见 [RT-607](runtime.md#失败与生命周期) |
| FE-708 | 直接访问文件和网络 | 🚫 | 脚本不能直接访问操作系统的文件系统或网络接口。宿主导入范围见[模块链接](runtime.md#模块链接) |

### 2.8 布局与初值

| 编号 | 特性 | 状态 | 可观察结果与限制 |
|---|---|:---:|---|
| FE-801 | 标量宽度 | ✅ | `bool/sbyte/byte` 为 1 字节，`short/ushort` 为 2，`int/uint/float` 为 4，`long/ulong/double` 为 8。枚举取底层类型的大小和对齐，布尔初值编码为 0 或 1 |
| FE-802 | 实例字段排列 | ✅ | 派生类以基类完整字段区为前缀，继承其对齐和引用偏移。每层按声明顺序追加字段，自动属性的后备字段按属性的声明位置排列。每项向上对齐，末尾补齐到最大字段对齐。空根类字段区大小和对齐均为 1。布局不计对象头 |
| FE-803 | 值嵌套与托管引用 | ✅ | 值字段内嵌，类、接口和委托引用的大小和对齐均为 4。嵌套值的 `references` 递归加上字段偏移。直接或间接值递归由 Roslyn 拒绝，引用环允许 |
| FE-804 | 静态字段区 | ✅ | 跨类型按源码树和声明顺序排列。排除常量及实例字段。空区大小 0、对齐 1。字段名含所属类型。普通字段相对模块静态基址，泛型静态字段相对封闭类型的独立基址 |
| FE-805 | 静态数据编码 | 🟡 | 默认全零，显式常量在转换到目标类型后按小端写入。元组字面量可嵌套，叶子须为常量或 `default`。负值、浮点数、枚举和空引用保留对应表示。方法调用及用户对象分配不能作为初值 |
| FE-806 | 内联数组布局 | 🟡 | `length=N`，`stride` 为含尾部填充的元素大小，`size=N×stride`。长度非正、实例字段数不为 1 或元素含引用时拒绝 |
| FE-807 | 大小限制 | 🟡 | 单一字段区、单个内联数组和整个模块静态区分别允许至 16 MiB，超过即拒绝。方法帧另计，见 BE-205 |
| FE-808 | 布局声明与自定义打包 | ⬜ | 当前不接受 `StructLayout` 和自定义打包。宿主按清单的 `size/alignment/fields/references` 核对布局 |
| FE-809 | 自定义字段偏移 | 🚫 | 字段偏移由编译器按 FE-802 的规则计算，脚本不能用 `FieldOffset` 指定偏移 |

### 2.9 常量与引用程序集

| 编号 | 特性 | 状态 | 可观察结果与限制 |
|---|---|:---:|---|
| FE-901 | 常量表达式遍历 | 🟡 | 常量折叠也检查子节点。覆盖枚举值、默认形参、内联长度、静态初值、字段和局部常量、分支标签。引用命名常量时在声明处检查其初值 |
| FE-902 | 禁用操作折叠 | ⬜ | 不允许通过折叠绕过不支持的类型、库常量或浮点取余。常量结果类型合法也可能报错 |
| FE-903 | 最小有符号整数与 −1 | 🟡 | 对 Roslyn 接受的 `int/long` 最小值除以或模 −1，必须在编译期取值的场合拒绝。可执行表达式保留 trap，常量短路和未选条件分支跳过该操作 |
| FE-904 | 开发期引用 | 🟡 | [ScriptReference.cs](../../frontend/ScriptReference.cs) 要求 `.ref.dll` 配同名 `.json`，核对 ABI 版本（2、3、4 或 5）、必需的清单字段和程序集 SHA-256。缺文件、错误后缀和摘要不符均失败 |
| FE-905 | 模块身份 | ✅ | 程序集名须与清单模块名相同。模块名冲突按不区分大小写检查，拒绝重复引用和自引用 |
| FE-906 | 传递依赖 | ✅ | 所有传递依赖都要显式提供，依赖身份含目标模块名和完整清单摘要。缺失或不匹配时编译失败 |
| FE-907 | 外部字段布局 | ✅ | 按元数据名解析类型，嵌套类型用 `+` 分隔。公开或对外部派生类可见的非常量字段需能匹配清单字段名与类型。引用程序集省略私有定义时，清单仍保留已计算的布局和根偏移 |
| FE-908 | 引用程序集输出 | ✅ | Roslyn 仅发射元数据，省略私有成员。可供其他模块绑定类型和签名，运行时执行入口来自 Wasm，链接能力见 BE-501 至 BE-505 |
| FE-909 | 引用模块的接口成员 | ✅ | 按成员 ID 核对引用程序集与清单中的接口实例方法和访问器。缺少接口元数据、槽号与数组顺序不一致、成员或 Wasm 签名不符时编译失败。静态抽象成员按具体实现的链接键解析，见 BE-501 |

### 泛型实参与约束

泛型实参可以是受支持的标量、枚举、委托和脚本类型，包括嵌套组合，如 `Box<Pair<long>>`。支持 `where T : class`、`struct`、基类或脚本接口约束，以及 `where T : new()` 下的 `new T()`。可用 `new T { N = 8 }` 初始化约束中可见的字段。泛型方法体仍须满足脚本的存储和调用限制。例如，`ref T` 只允许特化为值类型，接口实例派发要求引用类型，不能通过类型参数引入装箱。未实例化的定义只接受声明和 Roslyn 检查，特定布局和方法体的后端限制在实例化时检查。

### 2.10 求值边界

| 编号 | 特性 | 状态 | 可观察结果与限制 |
|---|---|:---:|---|
| FE-1001 | 类型推断和提升 | ✅ | 无后缀整数字面量按范围推断，普通小数为 `double`，带 `f` 为 `float`。两个 `byte` 相加提升为 `int`，整数除法向零截断 |
| FE-1002 | 结构体浅复制 | ✅ | 复制后修改嵌套值不影响原值，复制的引用字段仍指向同一对象。类的构造顺序见 [BE-304](compiler.md#表达式调用与控制流) |
| FE-1003 | 视图别名与只读性 | 🟡 | 视图副本共享元素存储，按值取元素产生副本。经只读视图写入嵌套字段被拒绝。不能将视图存入字段、返回或捕获 |
| FE-1004 | 编译通过后的动态检查 | 🟡 | 空引用解引用、动态下标越界、整数除零和受检溢出会 trap。编译期已知的非法常量或常量下标也可能先由 Roslyn 拒绝 |
