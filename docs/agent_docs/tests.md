# SynmerScript 正式测试与实现对照

[前端语言子集](language-subset.md) · [后端特性与构建](compiler.md) · [运行时特性与宿主](runtime.md) · [内存模型](memory-model.md) · [性能测试](performance.md)

## 运行和定位

[测试项目](../../tests/SynmerScript.Tests.csproj) 使用 .NET 8、xUnit 和 VSTest。先满足[构建依赖](compiler.md#msbuild-构建)，包括 Binaryen 的 `wasm-opt` 和 Zig 或配置了 WASI SDK 的 Clang。在仓库根目录运行以下命令。第一行执行完整套件，其余各行分别选择 Release、一个测试类、一组前端诊断和一个测试方法。

```text
dotnet test tests/SynmerScript.Tests.csproj
dotnet test tests/SynmerScript.Tests.csproj -c Release
dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~GcTests"
dotnet test tests/SynmerScript.Tests.csproj --filter "DisplayName~FE-213"
dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~ExecutionTests.CallsAndCopies"
```

[Scripts.cs](../../tests/Scripts.cs) 在独立临时目录中写入脚本，通过 `dotnet` 调用实际编译器和宿主。测试结束时删除目录。共享夹具只复用编译产物，每个执行用例创建自己的运行时。前端诊断使用源码中的 `FE` 编号作为参数，其他用例按下表的方法名定位。一个方法可有多组输入，也可检查多条契约。表中列出的场景限定了验证范围。

| 结果 | 判定方式 |
|---|---|
| 编译拒绝 | 编译器退出码为 1。检查 Roslyn 的 `CSxxxx` 或子集错误的具体原因。`ChecksSource` 还核对子集诊断的路径、行列、`SS0001` 及没有生成 Wasm |
| 编译成功 | 检查产物、清单或 Wasm 执行结果。结构断言读取优化前的 WAT。脚本优化开关与 .NET 的 Debug、Release 配置独立 |
| 加载失败 | 在 `Runtime` 构造期间检查异常类型和对应的失败原因 |
| 宿主参数错误 | 检查 `ArgumentException`，随后在同一实例上成功调用有效入口 |
| 执行期 trap | 检查 `TrapException`。宿主生命周期用例再检查关闭后的 `ObjectDisposedException`。直接测试 C 导出时独立创建 Store |

## 值元组

[TupleTests.cs](../../tests/TupleTests.cs) 覆盖 FE-210。可用 `dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~Tuple|DisplayName~FE-210"` 同时执行元组用例、GC 用例和前端诊断。

| 编号 | 验证内容 |
|---|---|
| FE-805、BE-203、BE-212 | `ValuesAndConversions` 在两种优化设置下验证静态初值、泛型返回、嵌套副本、按引用修改、内联数组、长元组、具名构造实参、闭包捕获和受检窄化 trap |
| BE-307、BE-412 | `ComparisonOrder` 检查两侧操作数的求值顺序、逐元素转换与比较的短路、重载、空引用、委托、NaN 和受检用户转换 |
| FE-802、FE-803、BE-502 | `LayoutAndModuleIdentity` 核对混合字段对齐与嵌套引用偏移，跨模块读取具名结果和字段，用不同元素名访问同一个泛型静态字段 |
| BE-206、RT-504 | [GcTests.cs](../../tests/GcTests.cs) 的 `NestedTupleKeepsReferenceAcrossCollection` 在构造后续元素和返回后触发回收，验证嵌套元组中先写入的对象仍存活 |

## MathF 数学库

[MathFTests.cs](../../tests/MathFTests.cs) 覆盖 [MathF 的 3 个常量和 44 个方法签名](stdlib.md#mathf)。`MathModules` 为每个签名编译直接调用和方法组委托调用两种入口。带 `Via` 前缀的入口通过 `Func` 调用，覆盖 FE-408、BE-315 和 RT-314。数值和 trap 用例在 Binaryen `-O2` 与 `-O0` 下分别执行。`RoundLowering` 的两组参数选择常量或动态实参，检查优化前的 WAT。

```text
dotnet test tests/SynmerScript.Tests.csproj -c Release --filter "FullyQualifiedName~MathFTests"
```

| 契约 | 用例及验证点 |
|---|---|
| FE-206、FE-402、FE-701、BE-302 | `ConstantsAndArgumentOrder` 分别通过表达式、常量字段和静态字段初值读取 `E`、`PI`、`Tau`。用带副作用的 `Atan2` 命名实参检查求值次数、源码顺序和形参位置 |
| FE-701、BE-410 | `InstructionsAndBitPatterns` 逐位核对 `Abs`、`Ceiling`、`Floor`、`Truncate`、单参数 `Round`、`Sqrt`、`BitIncrement`、`BitDecrement` 及两种倒数估计。检查 `Sign` 和 `ILogB` 的整数结果 |
| FE-701、BE-410、BE-411 | `BinaryAndScaling` 两两组合输入，检查 `Min`、`Max`、`MinMagnitude`、`MaxMagnitude`、`CopySign` 和 `IEEERemainder`，覆盖同幅异号与有符号零。对 `ScaleB` 检查正负指数、溢出和下溢 |
| FE-701、BE-411、RT-305 | `FusedMultiplyAdd` 检查一次舍入、乘积相消、中间乘积超出单精度范围、次正规数、有符号零和非有限参数 |
| FE-701、BE-411、RT-305 | `ElementaryFunctions` 对照 `Exp`、两种 `Log`、`Log2`、`Log10`、`Cbrt`、`Pow`、`Sin`、`Cos`、`Tan`、`Asin`、`Acos`、`Atan`、`Atan2` 及六种双曲和反双曲函数。二元函数包括特殊底数、定义域边界和不同象限 |
| FE-210、FE-701、BE-411 | `SinCosComponents` 通过具名字段、委托返回值解构及嵌套元组的分量访问分别导出正弦、余弦，核对分量顺序、零的符号、大角度和非有限输入 |
| FE-701、BE-410、BE-411、RT-305 | `RoundingOverloads` 核对全部四个 `Round` 重载，遍历 0 至 6 位、五种舍入模式及其组合。覆盖常量、动态参数与方法组，中点及相邻值和 `1e8f` 缩放边界。`RoundLowering` 检查常量向负无穷舍入生成 `f32.floor`，仅动态样例导入 `math.round_digits_mode` |
| FE-701、BE-410、BE-411、RT-603 | `InvalidArgumentsTrap` 检查 `Sign(NaN)`、越界位数和非法模式触发 `TrapCode.Unreachable`，并确认发生 trap 后运行时已关闭 |

**逐输入判定。** 公共输入包括正负零、最小次正规数、最大正次正规数、最小正规数、1 的相邻值、有限极值、无穷和 NaN。NaN 只比较类别，零和无穷要求符号一致。其余浮点结果默认逐位匹配。只有同号、非零且有限的结果才允许按浮点编码距离比较。`ElementaryFunctions` 允许 4 ULP，`SinCosComponents` 和命名实参的 `Atan2` 允许 2 ULP。这些容差用于本组样例。

**参考值。** 通常取宿主 .NET 的同签名 `MathF` 结果。两种倒数估计按脚本契约使用 `1f / x` 和 `1f / MathF.Sqrt(x)`。`Pow` 使用 `(float)Math.Pow(x, y)`，避免部分平台的 `MathF.Pow` 将接近最小次正规数的结果舍入为零。`SinCos` 分别取双精度 `Math.Sin` 和 `Math.Cos` 再转为单精度，减小大角度参数归约对参考值的影响。

## 泛型与跨模块实例

[GenericTests.cs](../../tests/GenericTests.cs) 使用真实的引用生成、Wasm 编译与宿主执行路径。用 `dotnet test tests/SynmerScript.Tests.csproj --filter GenericTests` 单独执行。

| 契约 | 用例及验证点 |
|---|---|
| FE-109、BE-301 | `SpecializeTypesAndInferredMethods` 覆盖嵌套类型实参、结构体复制、泛型类中的泛型方法、虚调用、类型推断、ref 交换和 new 约束。`ConstraintsDefaultsAndRecursiveCalls` 覆盖接口约束、默认值和同实参递归 |
| FE-109、BE-106 | `RejectInvalidSpecialization` 检查约束、无效实例、发布参数和扩大类型的递归。前端拒绝用例见 FE-109 |
| FE-109、FE-208、BE-502 | `OptionalValues` 将 [Optional.cs](../../stdlib/Optional.cs) 与调用方一起编译或作为源码库发布。验证空值与零值、`ValueOr` 实参求值、结构体副本、清空后的 `TryGetValue` 输出、空 `Value` 触发 trap，以及引用类型实参触发 CS0453 |
| FE-316、FE-406、FE-407、BE-315、BE-502 | `ExtensionsAndIndexersAcrossModules` 在预实例化和源码发布两种模式下分别开关优化，验证泛型扩展方法推断、按引用修改、只读借用，以及库中通过接口对派生类虚索引器执行复合赋值 |
| BE-501、BE-502 | `ClosedExportsWithoutSources`、`PublicSignaturesExportClosedTypes` 验证预实例化、签名自动导出及缺源码诊断。`SourcePackageAndBinaryExportsCanCoexist` 核对二进制优先和源码摘要。`PublishedBodyUsesOriginalPrivateState` 验证源码实例化读写原模块的私有字段并访问封闭类型的私有自动属性。`OverrideThroughNonGenericLibraryBase` 检查经非泛型中间类和接口继承的封闭泛型槽位 |
| FE-315、BE-305、BE-502、RT-312 | `AutoPropertiesAcrossModules` 在预实例化和源码发布两种模式下检查自动属性的虚派发、接口读写，以及泛型静态属性和实例属性在 GC 后的引用保活 |
| RT-209、RT-312 | `SiblingsShareIdentityDispatchAndStaticRoots` 验证兄弟模块的类型判断、接口派发、派生类重写、静态计数、不同模块同名实参的隔离与 GC 保活。[LoaderTests.cs](../../tests/LoaderTests.cs) 的 `ConflictingGenericInstance` 拒绝摘要、布局和静态区冲突 |

### 静态抽象接口成员

[StaticInterfaceTests.cs](../../tests/StaticInterfaceTests.cs) 覆盖泛型约束的实现选择、直接调用和跨模块发布。使用 `dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~StaticInterfaceTests|DisplayName~FE-318"` 同时运行执行用例和前端诊断。

| 契约 | 用例及验证点 |
|---|---|
| FE-111、FE-321、BE-316 | `StaticConstraintsOnClosedTypes` 覆盖继承约束、重载、显式泛型方法、属性复合赋值、`in`、受检运算和转换。两个封闭结构体的静态状态相互独立，WAT 中无 `ss_interface` 或 `call_indirect` |
| BE-212、BE-303、BE-316 | `InOperatorForwardsResult` 检查 `in` 结构体实参经泛型方法传入静态抽象加法，结果直写调用方的局部变量。关闭优化后 WAT 中仍无 `memory.copy` 或 `call_indirect` |
| FE-316、BE-412 | `ConditionalOperatorsShortCircuit` 检查 `true`、`false`、`&`、`\|` 的显式实现和右操作数求值次数。`CompoundAndIncrementThroughConversions` 验证内建运算前后的接口转换与后缀旧值 |
| FE-215、FE-321、BE-504 | `TypeTestNeedsNoBoxing` 验证结构体接口判断和不匹配分支。`AbstractMemberCannotBeHostEntry` 拒绝导出静态抽象声明 |
| FE-209、FE-321、RT-309 | `ClassConstraintPreservesInterfaceIdentity` 验证纯静态接口的实例槽数组为空，类仍可通过接口引用保留对象身份。覆盖静态属性 `??=` 和来自接口声明的可选实参 |
| FE-909、BE-315、BE-316 | `MixedInterfaceKeepsInstanceSlots` 检查混合接口的清单只含实例槽，派生类隐藏的静态方法不影响约束绑定，实例方法按实际类型派发 |
| BE-501、BE-502 | `ExplicitImplementationsAcrossModules` 将接口、结构体、算法和调用方分别编译。在算法预实例化和源码发布两种模式下验证显式方法、泛型方法、属性读写、加法和同源不同目标的转换 |

## 委托、事件与闭包

[DelegateTests.cs](../../tests/DelegateTests.cs) 和 [ClosureTests.cs](../../tests/ClosureTests.cs) 通过宿主执行脚本。下列命令一并运行 [FrontendTests.cs](../../tests/FrontendTests.cs) 的 FE-408 诊断、[LoaderTests.cs](../../tests/LoaderTests.cs) 的回调清单校验和 [RuntimeAbiTests.cs](../../tests/RuntimeAbiTests.cs) 的委托节点测试。

```text
dotnet test tests/SynmerScript.Tests.csproj --filter "FullyQualifiedName~DelegateTests|FullyQualifiedName~ClosureTests|DisplayName~FE-408|FullyQualifiedName~InvalidDelegateCallback|FullyQualifiedName~RuntimeAbiTests.Delegate"
```

| 契约 | 用例及验证点 |
|---|---|
| FE-408、BE-106、BE-315 | `MethodGroupsAndAnonymousFunctions` 在两种优化设置下检查 ABI 5、自定义泛型委托、框架委托、显式构造、匿名方法、静态 Lambda、数学函数和结构体接收者副本 |
| FE-408、RT-314、RT-316 | `MethodGroupIdentityAndDispatch` 检查接收者只求值一次、扩展方法绑定、虚方法与接口实现的相等性，以及不同接收者和显式 `base` 绑定的区别 |
| BE-316、RT-312、RT-314 | `StaticAbstractMethodGroups` 检查约束方法组绑定到结构体的公开实现和类的显式实现。`IndependentlySpecializedMethodGroups` 在两个模块分别特化同一泛型类，跨模块比较和移除直接绑定、接口绑定及虚方法绑定的处理函数 |
| BE-301、BE-302、BE-303、RT-315、RT-316 | `MulticastRemovalAndEquality` 检查空列表、顺序、重复订阅、最后一个匹配子序列、未匹配和原列表不变。`MulticastArgumentsAndLastResult` 检查实参求值次数、结构体副本、可选参数、`ref/out` 写回和最后一个结构体结果 |
| RT-315 | `RemoveLastOverlappingSubsequence` 用同一方法的不同接收者构造重叠和重复序列。`DelegateListSharing` 核对未匹配时的原地址、前缀复制和后缀共享。`DelegateTypeMismatch` 检查合并或移除不同类型的委托时触发 trap |
| BE-305、BE-306、BE-412 | `CompoundAssignmentThroughConversions` 检查结构体与委托之间的隐式转换、属性复合赋值的求值顺序，以及右侧清空原字段时左侧仍保留读到的列表 |
| FE-209、FE-318、FE-408 | `EventAccessorsAndConditionalInvocation` 验证经接口调用重写的访问器和空事件跳过实参。`StructEventInitializerAndCopy` 区分构造、复制和默认值。`EventChangesAffectNextInvocation` 检查静态事件在回调内增删订阅时的两次触发顺序 |
| BE-507、RT-506、RT-603 | `DelegateLayoutAndNominalHostTypes` 核对 12 字节节点、引用偏移、宿主根保活和同签名不同委托类型的拒绝。`NullReceiverAndNullDelegateTrap` 检查绑定空接收者和调用空委托的 trap |
| FE-109、BE-502、RT-312、RT-314 | `CrossModuleBindingsWithoutSource` 检查跨模块方法组退订、静态方法移除、仅凭引用程序集使用泛型委托和返回闭包。`PublishedGenericClosuresAndEvents` 检查源码特化的泛型事件与嵌套 Lambda |
| FE-408、BE-207、RT-506 | `EscapingClosuresShareVariablesPerActivation` 检查参数、局部变量和 `this` 的共享、不同实例隔离及引用环回收。`NestedAndRecursiveLambdas` 检查嵌套捕获和递归。`LoopCaptureScopes` 区分 `for` 初始化变量、循环体局部变量及 `foreach` 变量。`ConstructorInitializerAndPatternVariables` 检查构造器实参中的 `out var` 和模式变量 |
| BE-206、RT-504、RT-505、RT-506 | `InFlightEventKeepsCapturedStructAliveUntilReturn` 在首个处理函数清空事件后强制分配，验证后续处理函数捕获的结构体内引用仍可用，返回后可回收。`RepeatedCombinationAndRemovalUnderHeapPressure` 在四页内存内完成两万轮多播组合、移除和调用 |
| BE-212、BE-311、BE-312、BE-313 | `CapturedStructAssignmentReadsOldValue` 检查赋值右侧通过闭包读取结构体旧值。`LoopConditionsAndSwitchGuards` 检查循环条件中的 `out var`、失败守卫中捕获的模式变量、`ref` 写回和跨分支 `continue` |
| RT-314 | `InvalidDelegateCallback` 拒绝未声明的依赖、缺少的导出（含共享槽位的导出）、签名不符、同一导出或方法键的签名冲突，以及格式错误、未知或与回调冲突的派发键 |

## 前端

### 声明、表达式与诊断

实现见 [Compiler.cs](../../frontend/Compiler.cs)、[Constants.cs](../../frontend/Constants.cs) 和 [Program.cs](../../frontend/Program.cs)。方法体中的部分限制由[表达式](../../backend/Expressions.cs)、[调用](../../backend/Calls.cs)、[语句](../../backend/Statements.cs)和[存储](../../backend/Storage.cs)生成阶段检查。

主用例见 [FrontendTests.cs](../../tests/FrontendTests.cs)。`ChecksSource` 中按编号列出脚本和预期诊断，`null` 表示预期编译成功。继承、虚调用与类型转换见 [InheritanceTests.cs](../../tests/InheritanceTests.cs)。接口声明、派发和转换见 [InterfaceTests.cs](../../tests/InterfaceTests.cs)。正常执行还涉及 [ExecutionTests.cs](../../tests/ExecutionTests.cs)、[NumericTests.cs](../../tests/NumericTests.cs) 和 [HostTests.cs](../../tests/HostTests.cs)。

| 契约 | 用例及验证点 |
|---|---|
| FE-101、FE-102、FE-103、FE-107 | `MultipleFilesShareNamesAndConstants` 跨文件绑定两种命名空间、全局导入、静态导入、别名与嵌套枚举，条件编译选中结果 11。未导出的公开方法不能调用。拒绝覆盖两种诊断指令 |
| FE-104、FE-105、FE-106、FE-108、FE-109 | 拒绝顶级语句、partial、file、Flags、泛型虚方法、泛型接口实例方法、变体与不满足约束的类型。`ModuleTests.InvalidCompilerOptions` 拒绝传入项目文件。`StaticBytesAndArrayStride` 接受内联数组特性 |
| FE-201、FE-202、FE-205、FE-206 | `IntegerResults`、`FloatingPointAndMath`、`MultipleFilesShareNamesAndConstants`、`CallsAndCopies` 验证标量、枚举、类型推断、两种 default 及命名常量。拒绝未赋值局部量和含禁用运算的常量 |
| FE-203、FE-204、FE-208、FE-209、FE-210、FE-211、FE-212 | 接受 `??`、后缀 `!`、`sizeof(int)` 和 `(int, int)` 返回值。拒绝 `sizeof(decimal)`、char、decimal、两种本机整数、字符串、nameof、可空值类型、object、装箱比较、含字符串的元组和超出浮点二元组范围的解构。字段和索引器的条件访问产生 `int?` 时，即使随后使用 `?? 0` 也拒绝编译 |
| FE-207、FE-213、FE-214 | `CallsAndCopies` 检查引用身份，`MultipleFilesShareNamesAndConstants` 检查别名。拒绝同布局异名结构体的隐式赋值，逐项验证 CS8600、CS8601、CS8602、CS8603、CS8604、CS8618、CS8625 |
| FE-301、FE-302、FE-305、FE-307、FE-308、FE-310、FE-311、FE-313、FE-314、FE-315 | `CallsAndCopies` 验证密封类、只读结构体、构造顺序、必填字段、显式访问器和标量 new()。`InvalidObjectsTrap` 的 uninitialized 行展示宿主直接构造后读取未初始化引用的后果。接受结构体字段初值、自定义无参结构体构造器、目标类型推断的类构造和显式 init。拒绝结构体带字段初值却缺少实例构造器、在普通方法中写入 `init` 属性、只读赋值、漏填 required、嵌套成员初始化 |
| FE-306、FE-308、FE-311、FE-315、BE-304、BE-305 | `AutoProperties` 在两种优化设置下验证字段和属性初值的顺序、构造器链、私有 setter、必填 `init`、只读结构体和 `with` 复制。`ChecksSource` 拒绝越权写入只读或 `init` 属性、漏填必填属性、非法静态初值及缺少构造器的带初值结构体 |
| FE-303、FE-312、FE-315 | `ConstructionAndSlots` 验证先声明派生类、`this` 与 `base` 链、字段初值执行次数、构造期间的动态派发和 `new virtual`。`SynthesizedConstructorSelectsAccessibleBase` 验证隐式基类调用的可见性及可选 `in` 参数。`InheritedAccessorsAndTypedCalls` 验证隐藏字段和仅重写 getter 时的继承 setter。`GetterOnlyVirtualUpdateInConstructor` 验证基类构造器递增只读虚属性时读取派生类的值并写回基类字段 |
| FE-303、FE-304、FE-309、FE-312、FE-316、FE-317 | 接受表达式体索引器和自定义加法。拒绝引用返回索引器、未配对的相等重载、隐式使用显式转换、静态初值调用用户转换、继承密封类或框架类、未实现抽象成员、重写密封方法或 `object` 成员、record struct、ref struct、volatile、主构造器、递归构造器、静态构造器和终结器 |
| FE-207、FE-215、FE-318、FE-511 | `MultipleInterfacesAndExplicitMembers` 覆盖菱形继承、重载、显式方法和属性。`HiddenAndReimplementedMembers` 区分成员隐藏、重新实现和重写。`InterfaceCastsAndReferenceIdentity` 检查空接口、判空、接口间转换、声明模式、对象身份和强制转换失败。接受接口上的 `init` 和静态抽象方法，拒绝缺少实现、默认实现、`static virtual`、结构体实现含实例成员的接口、装箱和框架接口 |
| FE-401、FE-402、FE-403、FE-404、FE-405 | `CallsAndCopies` 验证递归、重载、命名与默认实参、值副本、同址 ref、in 右值、out 声明和丢弃槽。`ViewsAndBounds` 接受 scoped 按值视图。拒绝 ref 类引用和 scoped ref 视图 |
| FE-406、FE-407、FE-409、FE-410 | 拒绝 `ref readonly` 类引用参数、ref 局部与返回、局部函数、变长参数和 async |
| FE-408 | 接受显式指定或由 `var` 推断的 `Func`。拒绝委托引用返回、按引用传递类、变体声明，以及赋值、`??`、类型测试、模式匹配、方法组参数和返回值、重写返回值中的委托变体转换。拒绝异步 Lambda、非常量静态事件初值、非法捕获、从外部触发事件、不匹配的方法组和值类型接收者的扩展方法组 |
| FE-501、FE-502、FE-503、FE-504、FE-505、FE-506 | `CallsAndCopies`、`ViewsAndBounds`、`BranchesAndLoops` 及数值测试覆盖赋值、自增、移位、短路、受检运算和转换。拒绝浮点取余、常量溢出及未受检的动态浮点转整数 |
| FE-507、FE-508、FE-509、FE-510、FE-514 | `BranchesAndLoops` 验证循环、跳转、多标签、无匹配及空语句。`ViewsAndBounds` 验证只读视图遍历。接受布尔或带 `when` 的 `switch` 以及直接遍历内联数组，拒绝按引用遍历 |
| FE-215、FE-511、FE-512、FE-513、FE-515 | `ReferenceConversions` 检查向上转型、跨层 `is` 类型测试和局部变量绑定、`as`、强制向下转型、空值和不兼容引用 trap。接受 `is null`，拒绝带成员条件的属性模式、含 decimal 的常量模式、goto、throw 和 using 资源语句 |
| FE-601、FE-602、FE-603、FE-604、FE-605 | `ViewsAndBounds` 验证两种视图、长度、别名和动态边界。拒绝非法内联数组声明、含引用元素、只读写入、常量越界、视图构造、Slice、倒数索引和 stackalloc |
| FE-606、FE-607 | 拒绝数组返回和集合表达式所在的脚本，以及缺少引用的 List 类型 |
| FE-701、FE-702、FE-703 | `FloatingPointAndMath`、`IntegerResults` 检查 MathF、NaN 和整数极值。`ChecksSource` 接受 `MathF.Round(x, 2)` 和 `MathF.PI`，拒绝 `Math.Abs` |
| FE-704、FE-705、FE-706 | 拒绝 unsafe 指针、extern 和 lock。`InvalidCompilerOptions` 拒绝普通 DLL 引用 |
| FE-1001、FE-1002、FE-1003、FE-1004 | `IntegerResults` 检查字面量、byte 提升和有符号除法。`CallsAndCopies` 检查浅复制。`ViewsAndBounds` 区分视图别名与元素副本。拒绝视图返回和只读嵌套字段写入。`Traps`、`InvalidObjectsTrap` 覆盖动态错误 |

### 布局、常量与模块引用

实现见 [Layout.cs](../../frontend/Layout.cs)、[Constants.cs](../../frontend/Constants.cs)、[ScriptReference.cs](../../frontend/ScriptReference.cs) 和 [Compiler.cs](../../frontend/Compiler.cs)。用例见 [ModuleTests.cs](../../tests/ModuleTests.cs)、[FrontendTests.cs](../../tests/FrontendTests.cs) 和 [LinkTests.cs](../../tests/LinkTests.cs)。

| 契约 | 用例及验证点 |
|---|---|
| FE-801、FE-802、FE-803 | `EntityLayoutAndLiveBytes` 核对实例布局和内嵌引用。`StaticBytesAndArrayStride` 核对宽度、对齐、空字段区与枚举底层类型。`ChecksSource` 检查值递归 |
| FE-315、FE-802、FE-803、FE-804 | `AutoPropertyLayout` 核对普通字段与自动属性混排的实例和静态偏移、后备字段名、GC 引用偏移及初值读取结果 |
| FE-306、FE-804、FE-805 | `StaticBytesAndArrayStride` 逐字节核对跨文件静态区、负值、浮点、默认值、空根和补齐。`EntityLayoutAndLiveBytes` 检查空静态区。拒绝方法调用及 new S() 初值 |
| FE-806、FE-807、FE-808 | `StaticBytesAndArrayStride` 检查长度 3、步长 8、总长 24。`LayoutAcceptsExactlySixteenMiB` 接受上限，`StorageLimits` 分别拒绝超限的数组、实例区、静态区和方法帧。`ChecksSource` 拒绝自定义打包 |
| FE-901、FE-902、FE-903 | `ChecksSource` 把禁用操作嵌入枚举、默认参数、数组长度、字段、局部常量和 case 标签。最小有符号数与 −1 的除余在常量上下文被拒绝。`IntegerResults` 和 `Traps` 分别验证跳过与执行 |
| FE-904、FE-905、FE-906 | `InvalidCompilerOptions`、`ReferencesRequireCompleteMatchingSet` 和 `InconsistentReference` 检查后缀、缺失清单、ABI、必需字段、程序集摘要、重名、自引用和传递依赖 |
| FE-907、FE-908 | `LibraryAndDependencies` 检查嵌套类型元数据名、私有字段占用及根偏移、私有方法不可绑定。`InconsistentReference` 检查公开字段类型和静态字段名及虚方法签名不符。`SharedDependencyAndSeparateStatics` 通过真实引用程序集执行跨模块读写 |
| FE-909 | `MismatchedInterfaceReference` 在引用程序集不变的条件下，分别验证清单中多余成员、槽号错误和缺失接口元数据 |

## 后端

### 用户运算符和转换

[OperatorTests.cs](../../tests/OperatorTests.cs) 通过脚本入口验证 [Operators.cs](../../backend/Operators.cs) 的生成结果。用 `dotnet test tests/SynmerScript.Tests.csproj --filter Operator` 可同时运行 [GcTests.cs](../../tests/GcTests.cs) 中的运算符测试。

| 契约 | 用例及验证点 |
|---|---|
| FE-316、FE-501、FE-505、BE-305、BE-306、BE-412 | `ValuesAndWriteback` 在默认优化和 `--no-opt` 下检查一元和二元运算、普通与受检重载、索引器求值次数、前后缀结果、复合赋值的读写转换和 `foreach` 元素转换 |
| FE-404、BE-303、BE-402、BE-412 | `BorrowedOperandsAndNumericConversions` 检查 `in` 参数对同址写入的可见性、经用户转换执行内建自增时的窄值回绕及受检溢出 |
| FE-207、FE-209、FE-504、BE-307、BE-310 | `TruthAndShortCircuit` 记录 `true`、`false` 和按位逻辑重载的调用顺序。`EqualityAndCoalescing` 验证引用相等重载、继承的真值判断、`??` 对非空左侧的转换，以及 `?.` 和 `is { }` 判空时跳过相等重载 |
| FE-109、FE-209、BE-501、BE-502 | `GenericOperatorsAcrossModules` 分别使用预实例化和源码发布，验证泛型结构体加法、泛型 `??` 对零值的转换和仅目标类型不同的显式转换 |
| BE-206、BE-305、BE-502 | `OperatorKeepsGetterResultAcrossAllocation` 强制右侧分配触发 GC，检查跨模块加法收到的左侧对象 |

### 模块和方法体

模块实现见 [WasmModule.cs](../../backend/WasmModule.cs) 和 [Binaryen.cs](../../backend/Binaryen.cs)。帧、存储、调用和控制流分别见 [FunctionEmitter.cs](../../backend/FunctionEmitter.cs)、[Storage.cs](../../backend/Storage.cs)、[Calls.cs](../../backend/Calls.cs)、[Expressions.cs](../../backend/Expressions.cs) 和 [Statements.cs](../../backend/Statements.cs)。

用例见 [ModuleTests.cs](../../tests/ModuleTests.cs)、[ExecutionTests.cs](../../tests/ExecutionTests.cs)、[LanguageTests.cs](../../tests/LanguageTests.cs) 和 [GcTests.cs](../../tests/GcTests.cs)。

`LanguageTests` 为同一份脚本生成默认优化和 `--no-opt` 两个模块。每个输入分别用独立运行时验证两份结果。下表中的入口名对应 `ResultsWithAndWithoutOptimization` 和 `TrapsWithAndWithoutOptimization` 的第一个参数。使用 `Mark` 的入口用返回值记录求值顺序。

| 契约 | 脚本入口及验证点 |
|---|---|
| FE-212、FE-305、FE-311 至 FE-315 | `Widths` 检查基础类型大小。`Construction`、`Defaults`、`Implicit` 区分字段初值、构造器链、显式和隐式无参构造、泛型 `new()`、`default` 与 `init` 的执行顺序 |
| FE-314、FE-406、FE-510 | `Copy` 检查 `with` 对值字段和引用字段的浅复制。`Borrow` 验证只读参数调用可变方法时复制，且仍能观察同址写入。`Iterate` 验证直接遍历内联数组时复制当前元素并读到后续元素的修改 |
| FE-209、FE-316、BE-305、BE-310 | `NullTests`、`Fallback`、`Field`、`NullWrite`、`Index` 验证判空、短路、写回次数和赋值结果。`Named`、`Postfix` 检查命名下标的求值顺序和两个访问器各自的结构体实参副本 |
| FE-209、FE-318、BE-310 | `ConditionalAccess`、`ConditionalResult` 验证接收者只求值一次、接口索引器派发、下标和实参短路、属性读取及空结果回退。`Parenthesized` 验证括号结束条件访问链，后缀 `!` 保留空引用，解引用时触发 trap |
| FE-511、FE-602、BE-313 | `EmptyPattern` 检查非空判断、类型收窄和守卫中的变量绑定。`ViewPatterns` 在 `is` 和两种 `switch` 中检查空属性模式，覆盖默认视图、可写视图与只读视图以及绑定后的别名写入 |
| FE-509、FE-511、BE-313 | `Bool`、`Labels`、`Guard` 验证布尔分支、守卫顺序和模式绑定。`Range`、`Unsigned`、`Floating`、`State`、`Generic` 验证组合模式、无符号边界、NaN、枚举及泛型常量匹配。`Nested` 检查未选分支跳过除零。`Partial` 匹配时返回指定值，未匹配时触发 trap |

以下用例覆盖模块生成、存储、调用和控制流。

| 契约 | 用例及验证点 |
|---|---|
| BE-101、BE-102、BE-103 | `NoInputAndHelp`、`InvalidCompilerOptions`、`MissingBinaryen` 检查命令行与工具缺失。`MultipleFilesShareNamesAndConstants` 检查默认命名。`CallsAndCopies` 在默认优化与 `--no-opt` 下执行同一组断言 |
| BE-104、BE-105、BE-106、BE-107 | `ArtifactIdentityAndFrameMap` 检查导入内存、Wasm 头、逐节长度、唯一 synmer 节与外部 JSON 完全相同、ABI 及引用程序集摘要。`EntityLayoutAndLiveBytes` 与 `LibraryAndDependencies` 检查类型编号、元数据和依赖摘要 |
| BE-108、BE-109 | `ArtifactIdentityAndFrameMap` 检查 1 字节静态数据后补齐到 4、两个根偏移 0 和 4、按需导入。`FloatingPointAndMath` 检查 math 导入 |
| BE-201、BE-202、BE-203 | `StaticBytesAndArrayStride` 检查有符号与无符号窄字段读取。`CallsAndCopies` 同时核对 memory.copy、memory.fill 和独立副本的写入效果。标量结果见下节 |
| BE-204、BE-205 | `ArtifactIdentityAndFrameMap` 在只能容纳一帧的栈上连续调用。`FloatingPointAndMath` 检查纯标量模块没有压栈。`LayoutAcceptsExactlySixteenMiB` 检查 16 MiB 结构体就地清零可达帧上限，`StorageLimits` 验证为两个独立值分配存储时超限 |
| BE-203、BE-212、BE-301、BE-412 | [OperatorTests.cs](../../tests/OperatorTests.cs) 的 `AdditionWritesIntoLocal` 核对两分量向量加法的 WAT。按值参数产生两次复制和 40 字节帧，`in` 参数产生零次复制和 24 字节帧。两者都直接清零并构造 `$dest`，执行结果相同 |
| BE-212、BE-304、BE-310、BE-502 | `ForwardStructResults` 在默认优化和 `--no-opt` 下检查跨模块虚调用、接口 getter、泛型构造、转换、条件分支、`with` 和一元运算的返回值及直写路径 |
| BE-206、BE-212、BE-306 | `StructDestinationCannotOverwriteInputs` 检查同址借用、实例接收者、初始化器自引用、静态字段和局部视图别名。`StructResultRootedDuringAndAfterConstruction` 在结构体构造期间及调用返回后触发 GC，验证局部结果槽中的引用 |
| BE-206、BE-207 | `StackLinkAcrossModules`、`EarlierOperandSurvivesAllocationAndConstructor` 验证跨分配的存活性。`ContinueClearsBranchAndConditionRoots` 检查从 switch 跳出时分支局部根和条件临时根均释放 |
| BE-206、BE-310 | `ConditionalAccessKeepsReceiverAndResultAlive` 分别在条件调用的实参和外层调用的下一实参中触发 GC，检查接收者和返回对象均存活到使用时 |
| BE-208、BE-209、BE-210 | `InvalidObjectsTrap` 验证空引用解引用。`ViewFrameTracksOnlyOwner` 核对视图副本 12 字节、长度偏移 4、唯一根偏移 8。`ViewsAndBounds` 检查下标只求值一次、首尾、−1 和等于长度两种越界 |
| BE-301、BE-302、BE-303 | `CallsAndCopies` 的 Shallow、Named、Borrow 验证接收者和隐藏结果地址顺序、命名实参按源码求值、默认值及 ref/in/out 的别名行为 |
| BE-304、BE-305、BE-306 | `CallsAndCopies` 的 Init、Property、Setter 记录构造实参、字段初值、构造器、初始化器和访问器的执行顺序。检查属性后缀递增只捕获一次接收者和 setter 修改副本后赋值结果仍独立 |
| BE-307、BE-308 | `CallsAndCopies` 的 Shallow 和 Borrow 验证引用身份与 in 防御性复制。`ChecksSource` 检查装箱比较 |
| FE-307、BE-309 | `ConstructorCopiesOtherReadonlyFields` 验证实例构造器中对其他对象的只读字段和静态只读字段调用自增方法后，两个原值仍为 0。`ReadonlyFieldReceiversDuringInitialization` 在两种优化设置下检查泛型类和只读结构体的构造器及 `init` 访问器，区分直接访问、`this` 的局部别名、继承字段和嵌套字段 |
| BE-310、BE-311、BE-312、BE-313 | `BranchesAndLoops` 验证短路与按位布尔运算的不同副作用、未选分支除零、for 迭代部分、后测循环和只求值一次的 switch。`ContinueClearsBranchAndConditionRoots` 验证跨层 continue |
| BE-314 | `ViewsAndBounds` 和 `ViewAndIterationKeepOwner` 检查空视图、集合快照、循环中改写原视图及回收期间所有者存活 |
| BE-211、BE-315、BE-412 | 通过 `ChecksSource` 验证数组、字符串、async、throw 和 decimal 等源码在编译期被拒绝 |
| BE-106、BE-109、BE-201、BE-305、BE-315 | `MultipleInterfacesAndExplicitMembers` 在两种优化设置下检查 ABI 3、共享父接口去重、实现类大小、`ss_interface` 和 `call_indirect`，并执行多接口属性读写 |
| BE-206、BE-301、BE-302、BE-303、BE-315 | `TypedCallKeepsReceiverAlive` 在两页内存中用后续实参清空原引用并触发回收，验证接收者只求值一次、可选参数、`ref` 写回及结构体结果 |

### 数值、链接与宿主包装器

实现见 [Numeric.cs](../../backend/Numeric.cs)、[Calls.cs](../../backend/Calls.cs)、[WasmModule.cs](../../backend/WasmModule.cs) 和 [HostEntries.cs](../../backend/HostEntries.cs)。用例见 [NumericTests.cs](../../tests/NumericTests.cs)、[LinkTests.cs](../../tests/LinkTests.cs)、[ExecutionTests.cs](../../tests/ExecutionTests.cs) 和 [HostTests.cs](../../tests/HostTests.cs)。

| 契约 | 用例及验证点 |
|---|---|
| BE-401、BE-402 | `IntegerResults` 和 `Traps` 比较回绕、窄化、byte 自增与移位写回、枚举自增和有符号乘法的边界 |
| BE-403、BE-404 | `IntegerResults`、`Traps` 覆盖 long 加减和取负、ulong 进借位、零乘数、正常乘积、溢出与除回时的特殊值 |
| BE-405、BE-406、BE-407 | `IntegerResults`、`Traps` 检查整数商和余数、除零、两种位宽的极小值与 −1、移位计数 65、符号扩展及同宽有无符号转换 |
| BE-408、BE-409 | `FloatingPointAndMath` 和 `Traps` 检查浮点升降精度、负零、无穷大、NaN、向零截断和窄目标范围。`ChecksSource` 拒绝动态非受检转换 |
| BE-410、BE-411 | `FloatingPointAndMath` 检查六条 f32 指令、中点取偶、WAT 中的 `math.sinf` 和 `math.cosf` 导入以及三角函数执行结果 |
| BE-501、BE-502、BE-503 | `LibraryAndDependencies` 检查构造器、访问器和重载的成员 ID。`SharedDependencyAndSeparateStatics` 检查各来源的全局量导入次数和读写结果。`InconsistentReference` 检查缺失链接 |
| BE-504、BE-509、BE-510 | `InvalidExports` 拒绝歧义、不可见方法、非法别名、字段、访问器、结构体实例与构造器、聚合结果、视图和 ref 参数 |
| BE-505、BE-506 | `EntryMetadataAndRootResults` 检查构造器和实例方法的元数据与句柄顺序。`IntegerResults`、`Traps` 区分布尔、窄整数和枚举的合法范围，允许未命名枚举值 |
| BE-507、BE-508 | `EntryMetadataAndRootResults` 验证可空参数、构造器和对象返回写根。`InvalidObjectsTrap` 检查空接收者、非法空值、类型错误和非空结果根 |
| BE-501、BE-502、BE-507、BE-508 | `CrossModuleDispatchAndRoots` 在三个模块间调用接口，检查基类非虚方法、显式实现、抽象方法和仅重写 setter 的属性、接口结果根和宿主接口方法入口。`InheritedExplicitMembersAcrossModules` 检查跨模块继承私有显式方法和访问器，同时重新绑定同一接口的公开实现 |
| BE-301、BE-304、BE-305、BE-315、BE-501、BE-507 | `ConstructionAndSlots` 同时运行优化和无优化版本并检查 WAT 的 `call_indirect`。`InheritedAccessorsAndTypedCalls` 覆盖虚方法重载、聚合结果、引用参数和多种标量。`AbstractConstructionIsRejected` 拒绝把抽象类构造器作为宿主入口 |

## 运行时

### 本地宿主与加载

实现见 [Program.cs](../../runtime/Program.cs)、[Runtime.cs](../../runtime/Runtime.cs) 和 [ScriptModule.cs](../../runtime/ScriptModule.cs)。用例见 [HostTests.cs](../../tests/HostTests.cs)、[LoaderTests.cs](../../tests/LoaderTests.cs)、[LinkTests.cs](../../tests/LinkTests.cs) 和 [NumericTests.cs](../../tests/NumericTests.cs)。加载器用例从一个可加载的最小模块出发，单独改变节、清单字段、依赖边或导入签名。

| 契约 | 用例及验证点 |
|---|---|
| RT-101、RT-102 | `CliNumbers`、`CliErrors`、`CliVoidAndHandles` 检查整数位模式、浮点小数点、无输出、句柄入口与格式错误。`SharedDependencyAndSeparateStatics` 传入多个依赖路径 |
| RT-103、RT-104、RT-105 | `ArgumentErrorsKeepStoreAlive` 拒绝裸链接、错误模块名和参数。`SharedDependencyAndSeparateStatics` 按模块选择同名入口。`IntegerResults` 与 `FloatingPointAndMath` 检查装箱类型和位模式 |
| RT-106、RT-107、RT-108 | `EntryMetadataAndRootResults`、`EntityLayoutAndLiveBytes`、`StaticBytesAndArrayStride` 检查对象入口、主模块清单与静态区。`OnlyRootsKeepCyclesAlive` 检查 Read 返回副本，`ReadAndDispose` 检查越界，`ReadAgainAfterGrowth` 检查增长后重新读取 |
| RT-201、RT-211 | `MinimalModuleAndSectionErrors`、`InvalidManifest` 检查缺失或重复 synmer 节、start 节、不可解析的 JSON、空模块名及不兼容 ABI |
| RT-202、RT-203 | `GraphAndDigestChecks` 检查模块名大小写、重名、额外模块、重复或缺失依赖。仅在 JSON 末尾增加换行也会触发摘要不符。`SharedDependencyAndSeparateStatics` 检查依赖顺序和共享依赖 |
| RT-206、RT-208 | `InvalidManifest` 检查本地类型 ID 超界或重复、静态数据不足、根越界和非零根初值。`StaticBytesAndArrayStride` 核对成功装载的字节 |
| RT-301、RT-302、RT-303 | `SharedDependencyAndSeparateStatics` 检查共享内存、模块静态区独立和相同本地类型 ID 的全局映射。`UnresolvedImports`、`IncompatibleImports` 检查未声明来源和内存最小页数 |
| RT-304、RT-305、RT-306、RT-307 | `UnresolvedImports` 拒绝加载与 GC 管理函数、WASI 和未登记的数学导入。`IncompatibleImports` 检查签名，包括显式导入的 `math.sinf`。`InvalidManifest` 检查缺失的链接、入口和错误的句柄列表 |
| RT-206、RT-308、RT-309、RT-310、RT-506 | `CrossModuleOverridesAndRoots` 在三个模块间传递派生实例，检查继承布局、私有字段及引用偏移、GC 后访问、宿主抽象方法入口、基类反向调用和密封重写。`InvalidVirtualTable` 拒绝无效基类、错误槽号、长度不匹配、未实现方法、缺少导出、签名或重写不兼容 |
| RT-106、RT-212、RT-213、RT-308、RT-309、RT-311、RT-506 | `CrossModuleDispatchAndRoots` 验证可空接口参数、错误类型拒绝、静态接口根在 GC 后仍可调用。`InvalidInterfaceMap` 拒绝接口槽号错误、无效类型、未声明依赖、映射重复、目标数量错误、空目标、缺少基类绑定、虚槽越界和签名不符 |

### 固定区、影子栈与回收

[RuntimeAbiTests.cs](../../tests/RuntimeAbiTests.cs) 通过 Wasmtime 直接实例化 [synmer.c](../../runtime/synmer.c) 构建的 `synmer.wasm`，检查 C 导出和线性内存。[HostTests.cs](../../tests/HostTests.cs) 与 [GcTests.cs](../../tests/GcTests.cs) 经由编译后的脚本及 [Runtime.cs](../../runtime/Runtime.cs) 检查同一套协议。

| 契约 | 用例及验证点 |
|---|---|
| RT-204、RT-205、RT-206、RT-210 | `PhaseAndCapacityChecks` 分别检查重复初始化、固定区与地址溢出、页数、非法类型、缺少登记、错误阶段和重复启动。`StaticAndFrameRoots` 检查预留区对齐和清零 |
| RT-206、RT-309、RT-310 | `InvalidBaseLayout` 拒绝自引用和过小的派生字段区。`ClassChainAndTableOffsets` 核对祖先链、空值、虚表起始索引及空接收者 trap |
| RT-212、RT-213、RT-309、RT-311、RT-501 | `InterfaceOffsetsAndTraps` 验证接口偏移为零和非零时的表索引，检查缺失接口、空接收者、分配接口和运行期登记触发 trap |
| RT-207、RT-209 | `InvalidOffsetTable` 检查表地址与槽偏移的范围和对齐。`StaticAndFrameRoots` 分别撤掉帧根与静态根，按后续分配的地址判断回收结果 |
| RT-401、RT-402 | `FrameDiscipline` 在 56 字节栈上同时放入 24 和 32 字节两帧，核对压栈清零、地址复用、非法根偏移、空栈、乱序弹出和容量耗尽 |
| RT-403、RT-404、RT-405、RT-406、RT-407 | `HandleBits` 检查低位槽号、高位代际及过期句柄。`RootLifetime` 检查占满、重复释放和复用。`EntryMetadataAndRootResults` 检查改写与清零。`ArgumentErrorsKeepStoreAlive` 拒绝跨运行时根和整数冒充句柄 |
| RT-501、RT-502、RT-503、RT-509 | `EntityLayoutAndLiveBytes` 核对对象头和字段区。`CoalescingAndFirstFit` 验证两个 16 字节块合并、优先取低地址、剩余 8 字节时整块使用、剩余 16 字节时拆分及复用清零 |
| RT-504、RT-505 | `CollectBeforeGrowthAndEnforcePageLimit` 在两页内先回收无根块，保活后再增长到三页。验证对象偏移、原数据、堆尾回退、页数保留和超限 trap |
| RT-506、RT-507 | `OnlyRootsKeepCyclesAlive` 验证普通整数不保活环。`StaticRootOwnsCrossModuleCycle` 检查两个模块分配的节点相互引用时静态根的作用。`StackLinkAcrossModules` 和 `ViewAndIterationKeepOwner` 检查活动帧中的嵌套引用和视图所有者 |
| RT-508 | `WorkCapacityCountsPendingObjects` 和 `OnlyRootsKeepCyclesAlive` 把工作表容量设为 1。共享引用与单链环可完成收集，两个独立宿主根同时待扫描时 trap |
| RT-601、RT-602、RT-603 | `MinimalModuleAndSectionErrors` 等加载用例检查构造失败。`ArgumentErrorsKeepStoreAlive`、`Traps` 与 `NestedTrapClosesAllModules` 分别检查调用前拒绝、执行出错和错误向整个 Store 传播 |
| RT-604、RT-605 | `FuelResetsOnHostCalls` 多次调用短循环，再用长循环触发 OutOfFuel。`ReadAndDispose` 验证重复释放安全，已关闭实例的入口、读取、收集与根操作均失败 |

## 内存模型验收

对应[首版验收场景](memory-model.md#8-首版验收场景)。`HeapModules` 在两页内存中预留 4096 字节影子栈、4 个宿主根和 8 个工作表槽。每个 Big 块占 18016 字节，堆能放下三个块。默认禁止增长，因此第四次分配必须回收。增长测试单独允许增加一页。

| 场景 | 用例与观测 |
|---|---|
| Entity 映射 | `EntityLayoutAndLiveBytes` 用独立的期望偏移读出 28 字节，检查 Position 从 4 开始、引用在 20 和 24、堆块为 40 字节 |
| 栈上 Link.Target | `StackLinkAcrossModules` 清空宿主根与静态根后跨模块分配，返回原偏移且字段仍为 42 |
| 后续实参触发回收 | `EarlierOperandSurvivesAllocationAndConstructor` 先占用两个块，首个实参或接收者占第三块。第二个实参的分配和构造器内连续分配均触发回收，两个值仍为 11 和 22 |
| 内联数组的临时所有者 | `InlineIterationKeepsTemporaryOwner` 在读取前两个元素之间触发回收，仍能从临时对象的字段读出 31 和 32 |
| 模式匹配的根生命周期 | `SwitchKeySurvivesGuardAndIsReleasedOnContinue` 在失败的守卫中触发回收，下一分支仍能读到原对象。执行 `continue` 后，后续调用可使用全部三个堆块 |
| 模块间引用环 | `StaticRootOwnsCrossModuleCycle` 由主模块与库各分配一个同类型节点，静态根存在时跳过两个活块，清空后下一次分配复用首地址 |
| 整数与旧句柄 | `OnlyRootsKeepCyclesAlive` 检查静态整数保留旧偏移时对象仍可回收。`RootLifetime` 的 stale 行检查同一槽复用后旧句柄失效 |
| 内存增长 | `ReadAgainAfterGrowth` 检查第三页从不可读变为可读，重新取得的对象偏移和字节内容保持一致 |
| 依赖布局不一致 | `InconsistentReference` 在编译期拒绝公开字段不符。`GraphAndDigestChecks` 在加载期拒绝依赖清单原始字节不符 |
| 工作表溢出和跨模块 trap | `WorkCapacityCountsPendingObjects` 与 `NestedTrapClosesAllModules` 检查运行时关闭后不能继续使用入口和根 |

### 覆盖边界

- 各编号的测试范围以表内列出的输入和观察结果为准。未穷举完整语法组合、依赖环检测、句柄代际回绕和所有工具链失败方式。
- BE-110、RT-109 对应的其他输出目标和 C++ 类型化借用尚未支持。布局与增长测试使用 Wasmtime 内存和 `Runtime.Read` 副本，无法证明原生指针的生命周期或 C++ 别名规则。
- RT-408、RT-510、RT-511 涉及的自动释放、弱根、其他回收策略和变长对象没有正向能力测试。
- RT-606、RT-607、RT-608 涉及的热重载、多线程、重入和不可信 MOD 隔离不在本地宿主的保证范围内。加载失败用例只检查指定格式及链接错误。
