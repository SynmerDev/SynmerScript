namespace SynmerScript.Tests;

public class FrontendTests : Scripts
{
    [Fact]
    public void MultipleFilesShareNamesAndConstants()
    {
        var first = Source("Game", """
            global using N;
            namespace N {
                public static class Outer {
                    public enum Flag : ushort { A = 1, B = 4 }
                    internal const int Bias = 2;
                    public static int Twice(int n) => n * 2;
                }
            }
            """);
        var second = Source("Score", """
            #define USE_FLAGS
            using static N.Outer;
            using Bits = N.Outer.Flag;
            namespace Example;
            public static class Score {
                public static int Count() {
                    const int n = Outer.Bias + 1;
            #if USE_FLAGS
                    var bits = Bits.A | Bits.B;
                    return Twice(n) + (int)bits;
            #else
                    return 0;
            #endif
                }
            }
            """);
        Compile(first, second, "--export", "Example.Score.Count").Success();
        using var vm = new Runtime(FilePath("Game.wasm"));
        Assert.Equal("Game", vm.ModuleName);
        Assert.Equal(11, vm.Call("Example.Score.Count"));
        Assert.Throws<ArgumentException>(() => vm.Call("N.Outer.Twice", 1));
    }

    [Theory]
    [InlineData("FE-104", "int i = 0;", "CS8805")]
    [InlineData("FE-105", "partial class C {}", "single class")]
    [InlineData("FE-105", "file class C {}", "single class")]
    [InlineData("FE-107", "#nullable enable\nclass C {}", "diagnostics or nullability")]
    [InlineData("FE-107", "#pragma warning disable\nclass C {}", "diagnostics or nullability")]
    [InlineData("FE-108", "[System.Flags] enum E { A }", "Only the InlineArray")]
    [InlineData("FE-109", "class C { public virtual T Id<T>(T x) => x; }", "Generic virtual")]
    [InlineData("FE-109", "interface I { T Id<T>(T x); }", "Generic virtual")]
    [InlineData("FE-109", "interface I<out T> {}", "variance")]
    [InlineData("FE-109", "class C<T> where T : class {} class U { C<int>? x; }", "CS0452")]
    [InlineData("FE-203", "class C { char c; }", "field type")]
    [InlineData("FE-203", "class C { decimal d; }", "field type")]
    [InlineData("FE-203", "class C { nint i; }", "field type")]
    [InlineData("FE-203", "class C { nuint i; }", "field type")]
    [InlineData("FE-204", "class C { const string Name = nameof(C); }", "NameOf")]
    [InlineData("FE-204", "class C { string F() => \"text\"; }", "script type")]
    [InlineData("FE-205", "class C { int F() { int x; return x; } }", "CS0165")]
    [InlineData("FE-208", "class C { int? x; }", "field type")]
    [InlineData("FE-208", "class C { int N; int F(C? x) => x?.N ?? 0; }", "script type 'int?'")]
    [InlineData("FE-208", "class C { int this[int i] => i; int F(C? x) => x?[0] ?? 0; }", "script type 'int?'")]
    [InlineData("FE-209", "class C { C F(C? x) => x!; }", null)]
    [InlineData("FE-209", "class C { C F(C? x) => x ?? this; }", null)]
    [InlineData("FE-210", "class C { (int,int) F() => (1,2); }", null)]
    [InlineData("FE-210", "class C { (int,(string,int)) F() => default; }", "field type 'string'")]
    [InlineData("FE-210", "class C { void F() { var (x,y) = (1,2); } }", "Deconstruction")]
    [InlineData("FE-210", "class C { void F((float,float) p) { (double x,double y) = p; } }", "Deconstruction")]
    [InlineData("FE-210", "[System.Runtime.CompilerServices.InlineArray(2)] struct A { (int,ARef?) p; } class ARef {}", "managed references")]
    [InlineData("FE-211", "class C { object F(int x) => x; }", "script type")]
    [InlineData("FE-211", "class C { bool F(int x) => (object)x == (object)x; }", "script type")]
    [InlineData("FE-212", "class C { int F() => sizeof(int); }", null)]
    [InlineData("FE-212", "class C { const int N = sizeof(decimal); }", "SizeOf")]
    [InlineData("FE-213", "class C { void F(C? x) { C y = x; } }", "CS8600")]
    [InlineData("FE-213", "class C { C y; C(C? x) { y = x; } }", "CS8601")]
    [InlineData("FE-213", "class C { int i; int F(C? x) => x.i; }", "CS8602")]
    [InlineData("FE-213", "class C { C? Next; int N; int F(C? x) => (x?.Next).N; }", "CS8602")]
    [InlineData("FE-213", "class C { C F(C? x) => x; }", "CS8603")]
    [InlineData("FE-213", "class C { void G(C x) {} void F(C? x) => G(x); }", "CS8604")]
    [InlineData("FE-213", "class C { C x; }", "CS8618")]
    [InlineData("FE-213", "class C { void G(C x) {} void F() => G(null); }", "CS8625")]
    [InlineData("FE-214", "struct A { int x; } struct B { int x; A F() => this; }", "CS0029")]
    [InlineData("FE-303", "sealed class A {} class B : A {}", "CS0509")]
    [InlineData("FE-318", "interface I { int Read(); } class C : I {}", "CS0535")]
    [InlineData("FE-318", "interface I { int Read() => 1; }", "public abstract instance")]
    [InlineData("FE-318", "interface I { static abstract int Read(); }", null)]
    [InlineData("FE-318", "interface I { static virtual int Read() => 0; }", "public abstract")]
    [InlineData("FE-318", "interface I { static abstract int Read(); } struct S : I {}", "CS0535")]
    [InlineData("FE-318", "interface I { int Read(); } interface J : I { static abstract int N {get;} } struct S : J { public int Read()=>1; public static int N=>2; }", "boxing")]
    [InlineData("FE-318", "interface I { static abstract int N {get;} } struct S : I { public static int N=>1; I Box()=>this; }", "boxing")]
    [InlineData("FE-318", "interface I { static abstract int N {get;} } struct S : I { public static int N=>1; bool Box()=>this is I i; }", "boxing")]
    [InlineData("FE-318", "interface I { int X { get => 1; } }", "public abstract instance")]
    [InlineData("FE-318", "interface I { int X { get; init; } }", null)]
    [InlineData("FE-318", "interface I {} struct S : I {}", "boxing")]
    [InlineData("FE-318", "class C : System.IDisposable { public void Dispose() {} }", "Unsupported interface")]
    [InlineData("FE-318", "interface I : System.IDisposable {}", "Unsupported interface")]
    [InlineData("FE-303", "class C : System.Exception {}", "base class")]
    [InlineData("FE-303", "abstract class A { public abstract void M(); } class B : A {}", "CS0534")]
    [InlineData("FE-303", "class A { public virtual void M() {} } class B : A { public sealed override void M() {} } class C : B { public override void M() {} }", "CS0239")]
    [InlineData("FE-303", "class C { public override int GetHashCode() => 1; }", "method declaration")]
    [InlineData("FE-304", "record struct R(int X);", "single class")]
    [InlineData("FE-304", "ref struct S {}", "ref structs")]
    [InlineData("FE-305", "struct S { int x = 3; public S(int y) {} }", null)]
    [InlineData("FE-305", "struct S { int x = 3; }", "CS8983")]
    [InlineData("FE-306", "struct S { static S s = new S(); }", "constant initializer")]
    [InlineData("FE-307", "class C { readonly int n; void F() => n = 1; }", "CS0191")]
    [InlineData("FE-308", "class C { public required int N; C F() => new C(); }", "CS9035")]
    [InlineData("FE-309", "class C { volatile int n; }", "Volatile")]
    [InlineData("FE-311", "struct S { public S() {} }", null)]
    [InlineData("FE-312", "class C(int x) {}", "single class")]
    [InlineData("FE-312", "class C { C() : this() {} }", "CS0516")]
    [InlineData("FE-312", "class C { static C() {} }", "method declaration")]
    [InlineData("FE-313", "class C { C F() => new(); }", null)]
    [InlineData("FE-314", "class C { int n; C x = new C(); C F() => new C { x = { n = 1 } }; }", "assignment in object initializer")]
    [InlineData("FE-315", "class C { int P { get; set; } }", null)]
    [InlineData("FE-315", "class C { int P { get; } void F() => P = 1; }", "CS0200")]
    [InlineData("FE-315", "class C { int P { get; init; } void F() => P = 1; }", "CS8852")]
    [InlineData("FE-315", "class C { public required int P { get; init; } C F() => new C(); }", "CS9035")]
    [InlineData("FE-315", "class C { static C P { get; } = new C(); }", "constant initializer")]
    [InlineData("FE-315", "class C { static int P { get; } = (int)1m; }", "script type")]
    [InlineData("FE-315", "struct S { int P { get; } = 3; }", "CS8983")]
    [InlineData("FE-315", "class C { int P { get => 1; init {} } }", null)]
    [InlineData("FE-315", "class C { int P { init {} } void F() => P = 1; }", "CS8852")]
    [InlineData("FE-316", "class C { int this[int i] => i; }", null)]
    [InlineData("FE-316", "class C { int x; ref int this[int i] => ref x; }", "method declaration")]
    [InlineData("FE-316", "struct S { public static S operator +(S x, S y) => x; }", null)]
    [InlineData("FE-316", "struct S { public static bool operator ==(S x, S y) => true; }", "CS0216")]
    [InlineData("FE-316", "struct S { public static explicit operator int(S x) => 1; int F() => this; }", "CS0266")]
    [InlineData("FE-316", "struct S { public static implicit operator int(S x) => 1; static int n = default(S); }", "constant initializer")]
    [InlineData("FE-317", "class C { ~C() {} }", "DestructorDeclaration")]
    [InlineData("FE-404", "class C { void F(ref C c) {} }", "ref/in/out")]
    [InlineData("FE-405", "class C { void F(scoped ref System.Span<int> s) {} }", "script type")]
    [InlineData("FE-406", "class C { int n; void F() { ref int r = ref n; } }", "Ref locals")]
    [InlineData("FE-406", "class C { int n; ref int F() => ref n; }", "method declaration")]
    [InlineData("FE-406", "class C { void F(ref readonly C x) {} }", "ref readonly")]
    [InlineData("FE-407", "class C { void F() { int G() => 3; } }", "LocalFunctionStatement")]
    [InlineData("FE-408", "class C { void F() { System.Func<int> f = () => 1; } }", null)]
    [InlineData("FE-408", "class C { int F() { var f = (int x) => x + 1; return f(2); } }", null)]
    [InlineData("FE-408", "delegate ref int Read();", "Delegate reference returns")]
    [InlineData("FE-408", "class C {} delegate void Update(ref C c);", "ref/in/out")]
    [InlineData("FE-408", "delegate void Handle<in T>(T value);", "variance")]
    [InlineData("FE-408", "class C { static void F() { System.Action a = async () => {}; } }", "Async and ref-returning")]
    [InlineData("FE-408", "class C { static event System.Action E = delegate {}; }", "constant initializer")]
    [InlineData("FE-408", "class A {} class B : A { void F() { System.Func<B> a = () => new B(); System.Func<A> b = a; } }", "Delegate variance")]
    [InlineData("FE-408", "using System; class A {} class B : A { Func<A> F(Func<B>? f, Func<A> g) => f ?? g; }", "Delegate variance")]
    [InlineData("FE-408", "using System; class A {} class B : A { bool F(Func<B> f) => f is Func<A>; }", "Delegate variance")]
    [InlineData("FE-408", "using System; class A {} class B : A { bool F(Func<B> f) => f is Func<A> g; }", "Delegate variance")]
    [InlineData("FE-408", "using System; class A {} class B : A { void Take(Action<B> f) {} Action<Action<A>> Bind() => Take; }", "Delegate variance")]
    [InlineData("FE-408", "using System; class A {} class B : A { Func<B> Make() => () => this; Func<Func<A>> Bind() => Make; }", "Delegate variance")]
    [InlineData("FE-408", "using System; abstract class A { public abstract Func<A> F(); } class B : A { public override Func<B> F() => () => this; }", "Delegate variance")]
    [InlineData("FE-408", "static class C { static int Read(this int n) => n; static System.Func<int> Bind(int x) => x.Read; }", "CS1113")]
    [InlineData("FE-408", "class C { void F(ref int n) { System.Action a = () => n++; } }", "CS1628")]
    [InlineData("FE-408", "class C { void F(int x) { System.Func<int> f = static () => x; } }", "CS8820")]
    [InlineData("FE-408", "class C { void F() { System.Span<int> s = default; System.Func<int> f = () => s.Length; } }", "CS8175")]
    [InlineData("FE-408", "class C { public event System.Action? E; } class D { void F(C c) => c.E?.Invoke(); }", "CS0070")]
    [InlineData("FE-408", "class C { void M(int n) {} void F() { System.Action a = M; } }", "CS0123")]
    [InlineData("FE-409", "class C { static void F(__arglist) {} }", "method declaration")]
    [InlineData("FE-410", "class C { async void F() {} }", "method declaration")]
    [InlineData("FE-502", "class C { float F(float x) => x % 2f; }", "Remainder")]
    [InlineData("FE-505", "class C { int F() => checked(int.MaxValue + 1); }", "CS0220")]
    [InlineData("FE-506", "class C { int F(float x) => (int)x; }", "require checked")]
    [InlineData("FE-509", "class C { void F(bool b) { switch(b) { case true: break; } } }", null)]
    [InlineData("FE-509", "class C { void F(int n) { switch(n) { case 0 when n==0: break; } } }", null)]
    [InlineData("FE-510", "class C { void F(System.Span<int> s) { foreach(ref int x in s) x++; } }", "Ref locals")]
    [InlineData("FE-510", "[System.Runtime.CompilerServices.InlineArray(2)] struct A { int x; } class C { void F(A a) { foreach (var i in a) {} } }", null)]
    [InlineData("FE-511", "class C { bool F(C? c) => c is null; }", null)]
    [InlineData("FE-511", "class C { int F(int n) => n switch { (int)2m => 1, _ => 0 }; }", "script type")]
    [InlineData("FE-511", "class C { int N; bool F(C x) => x is { N: > 0 }; }", "Unsupported pattern")]
    [InlineData("FE-512", "class C { void F() { goto end; end: return; } }", "Branch")]
    [InlineData("FE-513", "class C { void F() { throw new System.Exception(); } }", "Throw")]
    [InlineData("FE-515", "class C { void F() { using (null) {} } }", "Using")]
    [InlineData("FE-601", "[System.Runtime.CompilerServices.InlineArray(0)] struct A { int x; }", "CS9167")]
    [InlineData("FE-601", "[System.Runtime.CompilerServices.InlineArray(2)] struct A { int x,y; }", "CS9169")]
    [InlineData("FE-601", "class C {} struct S { C? x; } [System.Runtime.CompilerServices.InlineArray(2)] struct A { S e; }", "managed references")]
    [InlineData("FE-602", "class C { void F(System.Span<C> s) {} }", "script type")]
    [InlineData("FE-603", "class C { void F(System.ReadOnlySpan<int> s) { s[0] = 1; } }", "CS8331")]
    [InlineData("FE-603", "[System.Runtime.CompilerServices.InlineArray(2)] struct A { int x; } class C { int F(A a) => a[2]; }", "CS9166")]
    [InlineData("FE-604", "class C { void F() { var x = new System.Span<int>(); } }", "Construct views")]
    [InlineData("FE-604", "class C { int F(System.Span<int> s) => s.Slice(1).Length; }", "Unsupported method")]
    [InlineData("FE-605", "class C { int F(System.Span<int> s) => s[^1]; }", "ImplicitIndexerReference")]
    [InlineData("FE-605", "class C { void F() { System.Span<int> s = stackalloc int[2]; } }", "Unsupported")]
    [InlineData("FE-606", "class C { int[] F() => [1,2]; }", "script type")]
    [InlineData("FE-607", "class C { System.Collections.Generic.List<int>? items; }", "CS0234")]
    [InlineData("FE-701", "class C { float F(float x) => System.MathF.Round(x, 2); }", null)]
    [InlineData("FE-703", "class C { int F(int x) => System.Math.Abs(x); }", "Unsupported method")]
    [InlineData("FE-704", "unsafe class C { int* p; }", "CS0227")]
    [InlineData("FE-705", "class C { public static extern void F(); }", "method declaration")]
    [InlineData("FE-706", "class C { void F() { lock(this) {} } }", "Lock")]
    [InlineData("FE-803", "struct S { S s; }", "CS0523")]
    [InlineData("FE-805", "class C { static int n = F(); static int F() => 1; }", "constant initializer")]
    [InlineData("FE-805", "class C { static (int,int) p = (1,F()); static int F() => 1; }", "constant initializer")]
    [InlineData("FE-808", "using System.Runtime.InteropServices; [StructLayout(LayoutKind.Sequential, Pack=1)] struct S { int n; }", "Only the InlineArray")]
    [InlineData("FE-901", "enum E { X = (int)(5f % 2f) }", "Floating-point remainder")]
    [InlineData("FE-901", "class C { void F(int x = (int)'x') {} }", "script type")]
    [InlineData("FE-901", "[System.Runtime.CompilerServices.InlineArray((int)'x')] struct A { int x; }", "script type")]
    [InlineData("FE-901", "class C { void F(int x) { switch (x) { case (int)'a': break; } } }", "script type")]
    [InlineData("FE-902", "class C { const int N = (int)1m; }", "script type")]
    [InlineData("FE-902", "class C { void F() { const float P = System.MathF.PI; } }", null)]
    [InlineData("FE-902", "class C { static int X = (int)(3.5f % 2f); }", "Floating-point remainder")]
    [InlineData("FE-903", "class C { const long N = long.MinValue % -1; }", "trap in a constant")]
    [InlineData("FE-903", "class C { const int N = unchecked(int.MinValue / -1); }", "trap in a constant")]
    [InlineData("FE-1003", "class C { System.Span<int> F() => default; }", "script type")]
    [InlineData("FE-1003", "struct S { public int X; } class C { void F(System.ReadOnlySpan<S> s) { s[0].X++; } }", "CS8332")]
    public void ChecksSource(string contract, string source, string? diagnostic)
    {
        var result = Compile(Source(contract, source));
        if (diagnostic == null)
        {
            result.Success();
            return;
        }
        result.Failure(diagnostic);
        if (!diagnostic.StartsWith("CS", StringComparison.Ordinal))
            Assert.Matches($@"{contract}\.cs\(\d+,\d+\): error SS0001:", result.Stderr);
        Assert.False(File.Exists(FilePath(contract + ".wasm")));
    }

    const string Huge = "[System.Runtime.CompilerServices.InlineArray(16777216)] public struct Buffer { byte b; }";

    [Fact]
    public void LayoutAcceptsExactlySixteenMiB()
    {
        string wasm = Build("Limit", Huge + "public class C { public Buffer Data; void F() { Buffer b = default; } }", [], "--wat");
        var types = Manifest(wasm).GetProperty("types");
        Assert.Equal(2, types.GetArrayLength());
        Assert.All(types.EnumerateArray(), t => Assert.Equal(1 << 24, t.GetProperty("layout").GetProperty("size").GetInt32()));
        Assert.Contains("(call $ss_push (i32.const 16777216)", File.ReadAllText(FilePath("Limit.wat")));
    }

    [Theory]
    [InlineData("[System.Runtime.CompilerServices.InlineArray(16777217)] struct A { byte b; }", "Inline array")]
    [InlineData("class C { Buffer a; byte b; }", "Field storage")]
    [InlineData("class C { (Buffer, byte) a; }", "Field storage")]
    [InlineData("class C { static Buffer a; static byte b; }", "Field storage")]
    [InlineData("class C { void F() { Buffer a = default; Buffer b = a; } }", "Method frame")]
    public void StorageLimits(string extra, string region)
    {
        var result = Compile(Source("Limit", Huge + extra));
        result.Failure("SS0001: " + region + " exceeds");
    }
}
