// Coyote systematic-testing driver for DbCommandBuilder's SQL cache.
//
// The cache is a ConcurrentDictionary<Type, TypeMetadata>. Concurrent
// consumers of the same TRecord race each other on first access — the
// invariant is: every thread ends up with the SAME SQL string. The cache is
// process-wide, so only the first iteration would find it cold: the workers
// therefore share a fresh TypeMetadata per iteration and race its
// construction and its lazy INSERT SQL, which is what a first access does.
// Coyote's scheduler
// explores thousands of interleavings of those concurrent calls,
// covering paths that a "run this test 10 000 times" stress test would
// never reproduce reliably.
//
// That only holds once the assemblies have been through `coyote rewrite`,
// which is what puts Task.Run, Task.WaitAll and every await under the
// engine's control. concurrency.yaml rewrites them (coyote.rewrite.json
// lists which) before the weekly run. Everywhere else, the PR stages
// included, the tests run unrewritten: each iteration is then one ordinary
// run with the operating system's timing, a stress loop.
//
// To rewrite locally, build this project in Release and run, from its
// folder:
//   dotnet <nuget packages>/microsoft.coyote.cli/1.8.0/tools/net10.0/any/coyote.dll rewrite coyote.rewrite.json
// then `dotnet test --no-build -c Release`. `dotnet coyote` does not work:
// under the .NET 11 SDK it starts a .NET 11 host, which refuses net10.0
// assemblies.
//
// Refs #137.

using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Microsoft.Coyote;
using Microsoft.Coyote.SystematicTesting;
using Xunit;

// VSTHRD002: `Task.WaitAll` inside a `RunUnderCoyote(Action)` body is
// intentional — the Coyote scheduler drives the exploration in a
// synchronous body delegate, and rewriting these joins as `await` would
// pull them out of the Coyote-controlled scheduler. This is the same
// pattern in all four *ConcurrencyTests.cs files in this project.
#pragma warning disable VSTHRD002

namespace Wolfgang.Etl.DbClient.Tests.Concurrency;

[UsedImplicitly(ImplicitUseKindFlags.Default, ImplicitUseTargetFlags.WithMembers)]
// Abstract: DbCommandBuilder reads the shape through the type alone and never
// creates an instance, so there are no accessor bodies to leave unexecuted.
[Table("concurrent_probe")]
internal abstract class ConcurrentProbe
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    [Column("id")]
    public abstract int Id { get; set; }

    [Column("value")]
    public abstract string Value { get; set; }
}

public class DbCommandBuilderCacheConcurrencyTests
{
    // Iteration budget for the schedule-exploration engine. Low on PR,
    // higher on the scheduled workflow (env override picked up below).
    private static int Iterations =>
        int.TryParse(Environment.GetEnvironmentVariable("COYOTE_ITERATIONS"), out var n) && n > 0
            ? n
            : 100;

    /// <summary>
    /// Under any interleaving of N concurrent first-time builders of the
    /// same TRecord, every caller must observe the same SELECT SQL, and it
    /// is the one the cache hands out.
    /// </summary>
    [Fact]
    [Trait("Category", "Concurrency")]
    public void BuildSelect_is_race_free_under_concurrent_access()
    {
        RunUnderCoyote(() =>
        {
            const int workers = 4;
            var results = new string[workers];
            var tasks = new Task[workers];
            for (var i = 0; i < workers; i++)
            {
                var idx = i;
                tasks[i] = Task.Run(() =>
                {
                    results[idx] = DbCommandBuilder.BuildMetadata(typeof(ConcurrentProbe)).SelectSql;
                });
            }
            Task.WaitAll(tasks);

            // The cache must hand out the SQL every uncached build arrived at.
            var first = DbCommandBuilder.BuildSelect<ConcurrentProbe>();
            for (var i = 0; i < workers; i++)
            {
                Microsoft.Coyote.Specifications.Specification.Assert(
                    string.Equals(results[i], first, StringComparison.Ordinal),
                    "Worker {0} observed a different SELECT SQL than the cache: '{1}' vs '{2}'.",
                    i, results[i], first);
            }
        });
    }

    /// <summary>
    /// Same invariant, INSERT flavour. The INSERT SQL is a Lazy on the shared
    /// TypeMetadata, so the workers race its first evaluation: all must get
    /// the one string that evaluation produced.
    /// </summary>
    [Fact]
    [Trait("Category", "Concurrency")]
    public void BuildInsert_is_race_free_under_concurrent_access()
    {
        RunUnderCoyote(() =>
        {
            const int workers = 4;
            var metadata = DbCommandBuilder.BuildMetadata(typeof(ConcurrentProbe));
            var results = new string[workers];
            var tasks = new Task[workers];
            for (var i = 0; i < workers; i++)
            {
                var idx = i;
                tasks[i] = Task.Run(() =>
                {
                    results[idx] = metadata.InsertSql;
                });
            }
            Task.WaitAll(tasks);

            var first = results[0];
            for (var i = 1; i < workers; i++)
            {
                Microsoft.Coyote.Specifications.Specification.Assert(
                    ReferenceEquals(results[i], first),
                    "Worker {0} observed a different INSERT SQL string than worker 0.",
                    i);
            }
        });
    }

    // ------------------------------------------------------------------

    private static void RunUnderCoyote(Action body)
    {
        var config = Configuration.Create()
            .WithTestingIterations((uint)Iterations)
            .WithMaxSchedulingSteps(500)
            .WithVerbosityEnabled(Microsoft.Coyote.Logging.VerbosityLevel.Info);

        using var engine = TestingEngine.Create(config, body);
        engine.Run();

        var report = engine.TestReport;
        Assert.True(
            report.NumOfFoundBugs == 0,
            $"Coyote found {report.NumOfFoundBugs} bug(s). " +
            $"First: {(report.BugReports.Count > 0 ? report.BugReports.First() : "(no repro)")}");
    }
}
