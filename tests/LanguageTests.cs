namespace SynmerScript.Tests;

public class LanguageModules : Scripts
{
    public string[] Modules { get; }

    public LanguageModules()
    {
        string[] methods = [
            "Widths", "Construction", "Defaults", "Implicit", "Copy", "Borrow", "Iterate", "ViewPatterns",
            "NullTests", "Fallback", "Field", "NullWrite", "Index", "Named", "Postfix",
            "ConditionalAccess", "ConditionalResult", "Parenthesized", "EmptyPattern", "Bool", "Labels", "Range",
            "Unsigned", "Floating", "State", "Guard", "Generic", "Nested", "Partial"
        ];
        var exports = methods.Select(name => $"Cases.{name}={name}").ToArray();
        Modules = [Build("Optimized", SourceText, exports), Build("Plain", SourceText, exports, "--no-opt")];
    }

    const string SourceText = """
        using System;
        using System.Runtime.CompilerServices;

        struct Token {
            public int X = Cases.Mark(2);
            public int Y;
            public Token() { Cases.Mark(3); }
            public Token(int x) : this() { X += x; Cases.Mark(4); }
            public int Tag { init { Cases.Mark(5); Y = value; } }
        }
        struct ImplicitZero {
            public int X = 3;
            public ImplicitZero(int n) : this() { X += n; }
        }
        struct Cell {
            public int N;
            public void Bump() => N++;
        }
        [InlineArray(3)] struct Row { Cell first; }
        class Node {
            public int N;
            public Node(int n) => N = n;
            public void Visit(int n) => Cases.Mark(N + n);
        }
        struct Record {
            public Cell Value;
            public Node Link;
            public int Number { init => Value.N = value; }
        }
        interface IGrid { Node? this[int i] { get; } }
        class Grid : IGrid {
            public Node? Slot;
            public int Stored;
            public Grid Receiver() { Cases.Mark(1); return this; }
            public Node? Pending {
                get { Cases.Mark(2); return Slot; }
                set { Cases.Mark(4); Slot = value ?? new(9); }
            }
            public Node? this[int i] {
                get { Cases.Mark(3); return Slot; }
                set { Cases.Mark(5); Slot = value; }
            }
            public int this[int row, int col] {
                get { Cases.Mark(4); return row * 10 + col; }
                set { Cases.Mark(6); Stored = value + row * 10 + col; }
            }
            public int this[Cell c] {
                get { c.Bump(); return c.N; }
                set { Stored = c.N * 10 + value; }
            }
        }

        enum Phase : byte { Idle, Walk, Run, Stop }
        public static class Cases {
            static int trace;
            public static int Mark(int digit) { trace = trace * 10 + digit; return digit; }

            public static int Widths() {
                const int small = sizeof(bool) * 100 + sizeof(byte) * 10 + sizeof(short);
                return small * 10000 + sizeof(int) * 1000 + sizeof(long) * 100 + sizeof(float) * 10 + sizeof(double);
            }
            public static int Construction() {
                Token token = new(Mark(1)) { Tag = 7 };
                return trace * 100 + token.X * 10 + token.Y;
            }
            static T Make<T>() where T : new() => new();
            public static int Defaults() {
                Token zero = default;
                Token created = new();
                var generic = Make<Token>();
                return trace * 1000 + zero.X * 100 + created.X * 10 + generic.X;
            }
            public static int Implicit() {
                ImplicitZero zero = new();
                ImplicitZero explicitCall = new(4);
                return zero.X * 10 + explicitCall.X;
            }
            public static int Copy() {
                Record a = new() { Value = new() { N = 2 }, Link = new(3) };
                var b = a with { Number = 7 };
                b.Value.Bump();
                b.Link.N++;
                return a.Value.N * 100 + b.Value.N * 10 + a.Link.N;
            }
            static int Observe(ref readonly Cell read, ref Cell write) {
                read.Bump();
                int before = read.N;
                write.Bump();
                return before * 10 + read.N;
            }
            public static int Borrow() {
                Cell c = new() { N = 4 };
                return Observe(in c, ref c) * 10 + c.N;
            }
            public static int Iterate() {
                Row row = default;
                row[0].N = 1;
                row[1].N = 2;
                row[2].N = 3;
                int digits = 0;
                foreach (var cell in row) {
                    digits = digits * 10 + cell.N;
                    cell.Bump();
                    row[1].N = 7;
                }
                return digits * 10 + row[0].N;
            }
            public static int ViewPatterns() {
                Row row = default;
                Span<Cell> view = row;
                ReadOnlySpan<Cell> read = view;
                if (!(view is { }) || !(default(ReadOnlySpan<Cell>) is { })) return -1;
                if (view is { } alias) alias[0].N = 7;
                switch (read) {
                    case { } snapshot when snapshot[0].N == 7:
                        return view switch { { } => snapshot.Length };
                    case { }: return -2;
                }
            }

            static Node? Find(bool found) { Mark(1); return found ? new(7) : null; }
            public static int NullTests(bool found) {
                bool missing = Find(found) is null;
                bool present = Find(found) is not null;
                return trace * 100 + (missing ? 10 : 0) + (present ? 1 : 0);
            }
            public static int Fallback(bool found) {
                var item = Find(found) ?? new(Mark(2));
                return trace * 10 + item.N;
            }
            public static int Field() {
                Grid grid = new();
                var first = grid.Receiver().Slot ??= new(Mark(2));
                var again = grid.Receiver().Slot ??= new(Mark(3));
                return first == again && again == grid.Slot ? trace : -1;
            }
            public static int NullWrite() {
                Grid grid = new();
                var result = grid.Receiver().Pending ??= Find(false);
                return result is null && grid.Slot is not null ? trace : -1;
            }
            public static int Index(bool present) {
                Grid grid = new();
                if (present) grid.Slot = new(7);
                var result = grid.Receiver()[Mark(2)] ??= new(Mark(4));
                return result == grid.Slot ? trace * 10 + result.N : -1;
            }
            public static int Named() {
                Grid grid = new();
                int result = grid.Receiver()[col: Mark(2), row: Mark(3)] += Mark(5);
                return trace * 10000 + result * 100 + grid.Stored;
            }
            public static int Postfix() {
                Grid grid = new();
                Cell index = new() { N = 4 };
                int old = grid[index]++;
                return old * 1000 + grid.Stored * 10 + index.N;
            }
            static Grid? Lookup(int depth) {
                Mark(1);
                return depth == 0 ? null : new Grid { Slot = depth == 1 ? null : new Node(5) };
            }
            public static int ConditionalAccess(int depth) {
                ((IGrid?)Lookup(depth))?[Mark(2)]?.Visit(Mark(4));
                return trace;
            }
            public static int ConditionalResult(int depth) {
                var node = Lookup(depth)?.Pending ?? new Node(Mark(3));
                return trace * 10 + node.N;
            }
            public static int Parenthesized(int depth) => (Lookup(depth)?.Slot)!.N;
            public static int EmptyPattern(int depth) {
                IGrid grid = Lookup(depth)!;
                return grid switch {
                    Grid { } g when g.Slot is { } item => item.N,
                    { } => 1,
                    _ => 0
                };
            }

            public static int Bool(bool b) {
                switch (b) {
                    case true: return 3;
                    case false: return 7;
                }
            }
            public static int Labels() {
                switch (Mark(1)) {
                    case 2 when Mark(9) == 9: return -1;
                    case 1 when Mark(2) == 0: return -2;
                    case 1 when Mark(3) == 3: return trace;
                    default: return -3;
                }
            }
            public static int Range(int n) => n is < 0 or (>= 5 and < 10 and not 7) ? 1 : 0;
            public static int Unsigned(uint n) => n switch { > 0x7fffffffU => 1, _ => 0 };
            public static int Floating(double n) => n switch { double.NaN => 1, < 0 => 2, _ => 3 };
            public static int State(int n) => (Phase)n switch {
                Phase.Walk or Phase.Run => 1, >= Phase.Stop => 2, _ => 0
            };
            public static int Guard(int n) {
                Node? node = n == 0 ? null : new(n);
                return node switch {
                    null => 1,
                    Node item when item.N > 5 => item.N,
                    var rest when rest is not null => rest.N + 10,
                    _ => -1
                };
            }
            static int Classify<T>(T x) => x switch {
                null => 1, 0 => 2, long y when y == 0 => 3, _ => 4
            };
            public static int Generic() => Classify<Node?>(null) * 1000 + Classify(0) * 100 +
                Classify(0L) * 10 + Classify(0U);
            public static int Nested(int zero) {
                Cell c = Mark(1) switch {
                    1 when Mark(2) == 2 => new() { N = zero switch { 0 => 7, _ => 1 / zero } },
                    _ => new() { N = 1 / zero }
                };
                return trace * 10 + c.N;
            }
            public static int Partial(int n) => n switch { 1 => 42 };
        }
        """;
}

public class LanguageTests(LanguageModules scripts) : IClassFixture<LanguageModules>
{
    // In cases using Mark, the leading digits record evaluation order, followed by the observed values.
    [Theory]
    [InlineData("Widths", 112_4848)]
    [InlineData("Construction", 12345_3_7)]
    [InlineData("Defaults", 2323_0_2_2)]
    [InlineData("Implicit", 7)]
    [InlineData("Copy", 2_8_4)]
    [InlineData("Borrow", 4_5_5)]
    [InlineData("Iterate", 173_1)]
    [InlineData("ViewPatterns", 3)]
    [InlineData("NullTests", 11_10, 0)]
    [InlineData("NullTests", 11_01, 1)]
    [InlineData("Fallback", 12_2, 0)]
    [InlineData("Fallback", 1_7, 1)]
    [InlineData("Field", 121)]
    [InlineData("NullWrite", 1214)]
    [InlineData("Index", 12345_4, 0)]
    [InlineData("Index", 123_7, 1)]
    [InlineData("Named", 123456_37_69)]
    [InlineData("Postfix", 5_46_4)]
    [InlineData("ConditionalAccess", 1, 0)]
    [InlineData("ConditionalAccess", 123, 1)]
    [InlineData("ConditionalAccess", 12349, 2)]
    [InlineData("ConditionalResult", 13_3, 0)]
    [InlineData("ConditionalResult", 123_3, 1)]
    [InlineData("ConditionalResult", 12_5, 2)]
    [InlineData("Parenthesized", 5, 2)]
    [InlineData("EmptyPattern", 0, 0)]
    [InlineData("EmptyPattern", 1, 1)]
    [InlineData("EmptyPattern", 5, 2)]
    [InlineData("Bool", 7, 0)]
    [InlineData("Bool", 3, 1)]
    [InlineData("Labels", 123)]
    [InlineData("Range", 1, -1)]
    [InlineData("Range", 0, 4)]
    [InlineData("Range", 1, 5)]
    [InlineData("Range", 0, 7)]
    [InlineData("Range", 1, 9)]
    [InlineData("Range", 0, 10)]
    [InlineData("Unsigned", 0, int.MaxValue)]
    [InlineData("Unsigned", 1, uint.MaxValue)]
    [InlineData("Floating", 1, double.NaN)]
    [InlineData("Floating", 2, -1.5)]
    [InlineData("Floating", 3, -0.0)]
    [InlineData("State", 0, 0)]
    [InlineData("State", 1, 2)]
    [InlineData("State", 2, 3)]
    [InlineData("Guard", 1, 0)]
    [InlineData("Guard", 15, 5)]
    [InlineData("Guard", 6, 6)]
    [InlineData("Generic", 1234)]
    [InlineData("Nested", 12_7, 0)]
    [InlineData("Partial", 42, 1)]
    public void ResultsWithAndWithoutOptimization(string entry, int expected, params object[] args)
    {
        foreach (var module in scripts.Modules)
        {
            using var vm = new Runtime(module);
            Assert.Equal(expected, vm.Call(entry, args));
        }
    }

    [Theory]
    [InlineData("Partial", 0)]
    [InlineData("Parenthesized", 0)]
    [InlineData("Parenthesized", 1)]
    public void TrapsWithAndWithoutOptimization(string entry, int input)
    {
        foreach (var module in scripts.Modules)
        {
            using var vm = new Runtime(module);
            Assert.Throws<TrapException>(() => vm.Call(entry, input));
        }
    }
}
