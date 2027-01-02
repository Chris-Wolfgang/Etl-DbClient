// Invariants of DbCommandBuilder's SQL emitter over a fixed pool of
// hand-written record types, through the public Build* entry points and
// their per-type cache. The pool is the whole input domain: a higher
// iteration count repeats the same types in another order. Generated
// shapes are in GeneratedShapeFuzz.
//
// The iteration count is CsCheck.Iter (env var CsCheck_Iter; default 100).
// fuzz.yaml raises it for the scheduled run.
//
// Refs #129.

using System;
using System.Linq;
using CsCheck;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Fuzz;

public class DbCommandBuilderFuzz
{
    // A static pool of hand-shaped test types, drawn by index, that between
    // them exercise:
    // - identity key + regular columns
    // - composite key
    // - all-Key
    // - one-column
    // - NotMapped column present
    // - column names with mixed casing (dotted-i regression bait)
    private static readonly Type[] TypePool =
    {
        typeof(Shape.SingleColumn),
        typeof(Shape.IdentityKeyOnly),
        typeof(Shape.IdentityKeyWithColumns),
        typeof(Shape.CompositeKey),
        typeof(Shape.AllKey),
        typeof(Shape.WithNotMapped),
        typeof(Shape.MixedCase),
    };

    [Fact]
    [Trait("Category", "Fuzz")]
    public void Select_is_stable_across_calls()
    {
        // Identity property: the cache means BuildSelect<T>() must
        // return the exact same string on every call, whichever types
        // were built in between and on whichever of CsCheck's threads.
        Gen.Int[0, TypePool.Length - 1].Sample(idx =>
        {
            var t = TypePool[idx];
            var first = InvokeBuildSelect(t);
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(first, InvokeBuildSelect(t));
            }
        });
    }

    [Fact]
    [Trait("Category", "Fuzz")]
    public void Insert_shape_is_always_valid()
    {
        Gen.Int[0, TypePool.Length - 1].Sample(idx =>
        {
            var t = TypePool[idx];
            var sql = InvokeBuildInsert(t);
            // Shape invariants that must ALWAYS hold, per any record shape
            // BuildInsert supports:
            Assert.StartsWith("INSERT INTO ", sql, StringComparison.Ordinal);
            Assert.Contains(" VALUES ", sql, StringComparison.Ordinal);
            // One parameter per column, and no parameter twice.
            var valuesIdx = sql.IndexOf(" VALUES ", StringComparison.Ordinal);
            var columns = ParenthesizedList(sql[..valuesIdx]);
            var parameters = ParenthesizedList(sql[valuesIdx..]);
            Assert.Equal(columns.Length, parameters.Length);
            Assert.All(parameters, p => Assert.StartsWith("@", p, StringComparison.Ordinal));
            Assert.Equal(parameters.Length, parameters.Distinct(StringComparer.Ordinal).Count());
        });
    }

    [Fact]
    [Trait("Category", "Fuzz")]
    public void Update_shape_is_always_valid_when_type_has_key()
    {
        Gen.Int[0, TypePool.Length - 1].Sample(idx =>
        {
            var t = TypePool[idx];
            // Shapes whose Update SQL BuildUpdate rejects — no Key column
            // (SingleColumn) or every column is Key so the SET clause
            // would be empty (AllKey). The rejection paths are covered
            // by the per-PR suite; here we only fuzz the happy shape.
            if (t == typeof(Shape.SingleColumn) || t == typeof(Shape.AllKey)) return;

            var sql = InvokeBuildUpdate(t);
            Assert.StartsWith("UPDATE ", sql, StringComparison.Ordinal);
            Assert.Contains(" SET ", sql, StringComparison.Ordinal);
            Assert.Contains(" WHERE ", sql, StringComparison.Ordinal);
        });
    }

    // ------------------------------------------------------------------
    // Reflection helpers so we can call the generic Build* methods with
    // a runtime Type. DbCommandBuilder is `internal static`; the
    // InternalsVisibleTo entry in the runtime csproj lets us reach it.

    private static string InvokeBuildSelect(Type recordType) =>
        (string)typeof(DbCommandBuilder)
            .GetMethod(nameof(DbCommandBuilder.BuildSelect), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(recordType)
            .Invoke(null, null)!;

    private static string InvokeBuildInsert(Type recordType) =>
        (string)typeof(DbCommandBuilder)
            .GetMethod(nameof(DbCommandBuilder.BuildInsert), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(recordType)
            .Invoke(null, null)!;

    private static string InvokeBuildUpdate(Type recordType) =>
        (string)typeof(DbCommandBuilder)
            .GetMethod(nameof(DbCommandBuilder.BuildUpdate), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(recordType)
            .Invoke(null, null)!;

    // The items of the `(a, b, c)` list in `clause`. No name in the pool holds a comma or parenthesis.
    private static string[] ParenthesizedList(string clause) =>
        clause[(clause.IndexOf('(') + 1)..clause.IndexOf(')')].Split(", ");
}
