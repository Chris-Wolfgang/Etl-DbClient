using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Wolfgang.Etl.DbClient.SourceGenerator;
using Xunit;

namespace Wolfgang.Etl.DbClient.Tests.DocExamples;

/// <summary>
/// Runs <see cref="DbTableGenerator"/> over consumer code and compiles the result. The package ships
/// for .NET Framework and .NET Standard 2.0, whose projects default to C# 7.3, so the generated file
/// must compile there too.
/// </summary>
public class GeneratedCodeLanguageVersionTests
{
    // Every declaration shape the generator handles that C# 7.3 can express.
    private const string ConsumerCode = """
        using Wolfgang.Etl.DbClient;

        namespace Shop.Data
        {
            public class AuditedRow
            {
                public virtual string Note { get; set; }
            }

            [DbTable("orders")]
            public partial class Order : AuditedRow
            {
                [DbKey, DbColumn("order_id")]
                public int Id { get; set; }

                public string @class { get; set; }

                public override string Note { get; set; }

                [DbColumn("ignored", Skip = true)]
                public string Ignored { get; set; }

                public static int Shared { get; set; }

                public string this[int index] { get { return null; } }
            }

            public static partial class Container
            {
                [DbTable("nested_rows")]
                public partial class Nested<T>
                {
                    public T Value { get; set; }
                }
            }

            [DbTable("points")]
            public partial struct Point
            {
                [DbKey]
                public int X { get; set; }
            }

            [DbTable("no_columns")]
            public partial class Empty
            {
            }

            [DbTable("")]
            public partial class Unnamed
            {
                public int Id { get; set; }
            }
        }

        [DbTable("global_rows")]
        public partial class GlobalRow
        {
            public int Id { get; set; }
        }
        """;

    private const string RecordCode = """
        using Wolfgang.Etl.DbClient;

        namespace Shop.Data;

        [DbTable("records")]
        public partial record Entry(int Id);

        [DbTable("record_structs")]
        public partial record struct Slot(int Id);
        """;



    private static (Compilation Output, string[] GeneratedFiles) Generate(string code, LanguageVersion languageVersion)
    {
        var parseOptions = new CSharpParseOptions(languageVersion);
        var compilation = CSharpCompilation.Create
        (
            "Consumer",
            [CSharpSyntaxTree.ParseText(code, parseOptions)],
            Harness.MetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        var result = CSharpGeneratorDriver
            .Create([new DbTableGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _)
            .GetRunResult();

        return (output, result.GeneratedTrees.Select(t => t.ToString()).ToArray());
    }



    [Theory]
    [InlineData(LanguageVersion.CSharp7_3)]
    [InlineData(LanguageVersion.CSharp8)]
    [InlineData(LanguageVersion.Latest)]
    public void Generated_code_compiles_at_the_language_version_of_the_consumer(LanguageVersion languageVersion)
    {
        var (output, generatedFiles) = Generate(ConsumerCode, languageVersion);

        Assert.Empty(output.GetDiagnostics());
        Assert.Equal(4, generatedFiles.Length);
    }



    [Theory]
    [InlineData(LanguageVersion.CSharp7_3, false)]
    [InlineData(LanguageVersion.CSharp8, true)]
    public void Generated_code_enables_nullable_only_where_the_language_has_it(LanguageVersion languageVersion, bool expected)
    {
        var (_, generatedFiles) = Generate(ConsumerCode, languageVersion);

        Assert.All
        (
            generatedFiles,
            file => Assert.Equal(expected, file.Contains("#nullable enable", StringComparison.Ordinal))
        );
    }



    [Fact]
    public void Generated_code_for_records_compiles()
    {
        var (output, generatedFiles) = Generate(RecordCode, LanguageVersion.Latest);

        Assert.Empty(output.GetDiagnostics());
        Assert.Equal(2, generatedFiles.Length);
    }



    [Fact]
    public void Generated_members_extend_the_annotated_type()
    {
        var (output, _) = Generate(ConsumerCode, LanguageVersion.CSharp7_3);

        var members = output.GetTypeByMetadataName("Shop.Data.Order")!
            .GetMembers()
            .OfType<IFieldSymbol>()
            .Where(f => f.IsConst)
            .ToDictionary(f => f.Name, f => (string)f.ConstantValue!, StringComparer.Ordinal);

        Assert.Equal("INSERT INTO orders (order_id, class, Note) VALUES (@Id, @class, @Note)", members["Insert"]);
        Assert.Equal("SELECT order_id AS Id, class, Note FROM orders", members["Select"]);
        Assert.Equal("UPDATE orders SET class = @class, Note = @Note WHERE order_id = @Id", members["Update"]);
        Assert.Equal("DELETE FROM orders WHERE order_id = @Id", members["Delete"]);
    }
}
