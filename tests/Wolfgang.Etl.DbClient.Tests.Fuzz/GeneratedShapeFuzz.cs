// Fuzz over generated record shapes.
//
// DbCommandBuilderFuzz draws from a fixed pool of hand-written types, so more
// iterations only repeat the same cases. Here CsCheck generates the shape
// itself - how many properties, which of them are keys, database-generated or
// [NotMapped], and what the [Column] and [Table] names are - and a stand-in
// Type presents it to DbCommandBuilder.BuildMetadata, past the per-type cache.
//
// The iteration count comes from the CsCheck_Iter environment variable
// (default 100); fuzz.yaml raises it. CsCheck shrinks a failing shape and
// prints it together with the seed that reproduces it.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using CsCheck;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.Fuzz;

public class GeneratedShapeFuzz
{
    private static readonly string[] AwkwardNames =
    [
        "select", "[order id]", "\"a \"\"b\"\"\"", "`x,y`", "[VALUES (@p)]", "größe", "İd", "a@b",
    ];

    // Names a real schema may hold: keywords, quoted names with spaces and punctuation, non-ASCII
    // letters, and the dotted I that culture-sensitive casing would change.
    private static readonly Gen<string> ColumnNameGen = Gen.OneOf
    (
        Gen.String[Gen.Char["abcXYZ_09iI"], 1, 12],
        Gen.Int[0, AwkwardNames.Length - 1].Select(i => AwkwardNames[i])
    );

    private static readonly Gen<ColumnShape> ColumnGen =
        from name in ColumnNameGen
        from hasColumnAttribute in Gen.Bool
        from isKey in Gen.Bool
        from isNotMapped in Gen.Frequency((4, Gen.Const(false)), (1, Gen.Const(true)))
        from generated in Gen.Frequency
        (
            (3, Gen.Const((DatabaseGeneratedOption?)null)),
            (1, Gen.Const((DatabaseGeneratedOption?)DatabaseGeneratedOption.None)),
            (1, Gen.Const((DatabaseGeneratedOption?)DatabaseGeneratedOption.Identity)),
            (1, Gen.Const((DatabaseGeneratedOption?)DatabaseGeneratedOption.Computed))
        )
        select new ColumnShape(hasColumnAttribute ? name : null, isKey, isNotMapped, generated);

    private static readonly Gen<TableShape> ShapeGen =
        from table in ColumnNameGen
        from schema in Gen.OneOf(Gen.Const((string?)null), ColumnNameGen.Select(s => (string?)s))
        from columns in ColumnGen.Array[0, 8]
        select new TableShape(table, schema, columns);



    public sealed record ColumnShape(string? ColumnName, bool IsKey, bool IsNotMapped, DatabaseGeneratedOption? Generated)
    {
        public bool IsGenerated => Generated is DatabaseGeneratedOption.Identity or DatabaseGeneratedOption.Computed;
    }



    public sealed record TableShape(string Table, string? Schema, ColumnShape[] Columns)
    {
        // Property names are positional: what varies is the attributes, and two properties of one
        // type cannot share a name.
        public static string PropertyName(int index) => "P" + index;



        public string QualifiedName => Schema is null ? Table : Schema + "." + Table;



        // The mapped columns that `filter` keeps, as (column name, property name) pairs in
        // declaration order.
        public (string Column, string Property)[] Where(Func<ColumnShape, bool> filter) => Columns
            .Select((column, index) => (column, property: PropertyName(index)))
            .Where(x => !x.column.IsNotMapped && filter(x.column))
            .Select(x => (x.column.ColumnName ?? x.property, x.property))
            .ToArray();



        // CsCheck prints this for a failing shape.
        public override string ToString() => QualifiedName + "(" + string.Join("; ", Columns.Select(c => c.ToString())) + ")";
    }



    [Fact]
    [Trait("Category", "Fuzz")]
    public void Select_lists_every_mapped_column_of_any_shape() => ShapeGen.Sample(shape =>
    {
        var mapped = shape.Where(_ => true);
        var expected = mapped.Length == 0
            ? "*"
            : string.Join(", ", mapped.Select(c => string.Equals(c.Column, c.Property, StringComparison.Ordinal) ? c.Column : c.Column + " AS " + c.Property));

        Assert.Equal
        (
            "SELECT " + expected + " FROM " + shape.QualifiedName,
            Build(shape).SelectSql
        );
    });



    [Fact]
    [Trait("Category", "Fuzz")]
    public void Insert_writes_exactly_the_columns_the_database_does_not_generate() => ShapeGen.Sample(shape =>
    {
        var metadata = Build(shape);
        var written = shape.Where(c => !c.IsGenerated);

        AssertSqlOrRejected
        (
            () => metadata.InsertSql,
            written.Length > 0,
            () => "INSERT INTO " + shape.QualifiedName
                + " (" + string.Join(", ", written.Select(c => c.Column)) + ")"
                + " VALUES (" + string.Join(", ", written.Select(c => "@" + c.Property)) + ")"
        );
    });



    [Fact]
    [Trait("Category", "Fuzz")]
    public void Update_sets_the_writable_columns_and_matches_on_the_keys() => ShapeGen.Sample(shape =>
    {
        var metadata = Build(shape);
        var keys = shape.Where(c => c.IsKey);
        var set = shape.Where(c => !c.IsKey && !c.IsGenerated);

        AssertSqlOrRejected
        (
            () => metadata.UpdateSql,
            keys.Length > 0 && set.Length > 0,
            () => "UPDATE " + shape.QualifiedName
                + " SET " + string.Join(", ", set.Select(c => c.Column + " = @" + c.Property))
                + " WHERE " + string.Join(" AND ", keys.Select(c => c.Column + " = @" + c.Property))
        );
    });



    // Nothing else runs ToString while the properties hold, and it is all a failure report shows.
    [Fact]
    public void A_shape_prints_its_table_and_columns()
    {
        var shape = new TableShape("t", "s", [new ColumnShape("c", IsKey: true, IsNotMapped: false, Generated: null)]);

        Assert.StartsWith("s.t(ColumnShape { ColumnName = c, IsKey = True", shape.ToString(), StringComparison.Ordinal);
    }



    private static void AssertSqlOrRejected(Func<string> build, bool isBuildable, Func<string> expected)
    {
        if (isBuildable)
        {
            Assert.Equal(expected(), build());
        }
        else
        {
            Assert.Throws<InvalidOperationException>(build);
        }
    }



    // ------------------------------------------------------------------
    // Shape to type

    private static DbCommandBuilder.TypeMetadata Build(TableShape shape) =>
        DbCommandBuilder.BuildMetadata(new ShapeType(shape));



    // Attribute.GetCustomAttribute casts the result to Attribute[], so it has to be one.
    // ReSharper disable once CoVariantArrayConversion
    private static object[] Matching(IEnumerable<Attribute> attributes, Type attributeType) =>
        attributes.Where(attributeType.IsInstanceOfType).ToArray();



    /// <summary>
    /// The record type a <see cref="TableShape"/> describes, as reflection over its attributes and
    /// properties sees it. A type emitted with Reflection.Emit would do too, but takes milliseconds per
    /// case, so the weekly 100,000 cases per property would not fit in the job.
    /// </summary>
    private sealed class ShapeType(TableShape shape) : TypeDelegator(typeof(object))
    {
        public override object[] GetCustomAttributes(Type attributeType, bool inherit) =>
            Matching([shape.Schema is null ? new TableAttribute(shape.Table) : new TableAttribute(shape.Table) { Schema = shape.Schema }], attributeType);



        public override PropertyInfo[] GetProperties(BindingFlags bindingAttr) => shape
            .Columns
            .Select(PropertyInfo (column, index) => new ShapeProperty(TableShape.PropertyName(index), AttributesOf(column)))
            .ToArray();



        private static Attribute[] AttributesOf(ColumnShape column) => new Attribute?[]
            {
                column.ColumnName is null ? null : new ColumnAttribute(column.ColumnName),
                column.IsKey ? new KeyAttribute() : null,
                column.IsNotMapped ? new NotMappedAttribute() : null,
                column.Generated is { } generated ? new DatabaseGeneratedAttribute(generated) : null,
            }
            .OfType<Attribute>()
            .ToArray();
    }



    // Excluded from coverage: PropertyInfo is abstract, and reading a property's name and attributes
    // leaves most of the members it makes this class declare unused.
    [ExcludeFromCodeCoverage]
    private sealed class ShapeProperty(string name, Attribute[] attributes) : PropertyInfo
    {
        public override string Name => name;

        public override PropertyAttributes Attributes => PropertyAttributes.None;

        public override bool CanRead => true;

        public override bool CanWrite => false;

        public override Type PropertyType => typeof(int);

        public override Type? DeclaringType => null;

        public override Type? ReflectedType => null;

        public override object[] GetCustomAttributes(bool inherit) => Matching(attributes, typeof(Attribute));

        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => Matching(attributes, attributeType);

        public override bool IsDefined(Type attributeType, bool inherit) => Matching(attributes, attributeType).Length > 0;

        public override MethodInfo[] GetAccessors(bool nonPublic) => [];

        public override MethodInfo? GetGetMethod(bool nonPublic) => null;

        public override MethodInfo? GetSetMethod(bool nonPublic) => null;

        public override ParameterInfo[] GetIndexParameters() => [];

        public override object GetValue(object? obj, BindingFlags invokeAttr, Binder? binder, object?[]? index, System.Globalization.CultureInfo? culture) =>
            throw new NotSupportedException();

        public override void SetValue(object? obj, object? value, BindingFlags invokeAttr, Binder? binder, object?[]? index, System.Globalization.CultureInfo? culture) =>
            throw new NotSupportedException();
    }
}
