using System.Diagnostics;

namespace Meshmakers.Octo.ConstructionKit.Tests.Shared;

/// <summary>
///     Runs one explicit test of the calling test assembly in a process of its own and returns what that test reported.
///     For cases that need a time and memory limit of their own: a failing case reports its own exit code and does not
///     disturb the other tests.
/// </summary>
internal static class ChildProcessProbe
{
    private const string CaseVariable = "OCTO_TEST_PROBE_CASE";
    private const string ResultVariable = "OCTO_TEST_PROBE_RESULT";

    /// <summary>The managed heap of the child. A case that needs more fails.</summary>
    private const long HeapLimitBytes = 1536L * 1024 * 1024;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    /// <summary>Runs <paramref name="testMethod" /> of <paramref name="testClass" /> for one case.</summary>
    /// <returns>The text the child passed to <see cref="Report" />.</returns>
    public static async Task<string> RunAsync(Type testClass, string testMethod, string probeCase,
        CancellationToken cancellationToken)
    {
        var resultFile = Path.Combine(Path.GetTempPath(), $"octo-probe-{Guid.NewGuid():N}.txt");
        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in new[]
                 {
                     "exec", testClass.Assembly.Location, "-explicit", "only", "-method",
                     $"{testClass.FullName}.{testMethod}"
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment[CaseVariable] = probeCase;
        startInfo.Environment[ResultVariable] = resultFile;
        startInfo.Environment["DOTNET_GCHeapHardLimit"] = $"0x{HeapLimitBytes:X}";
        startInfo.Environment["DOTNET_DbgEnableMiniDump"] = "0";

        try
        {
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail($"The child process for '{probeCase}' did not end within {Timeout.TotalSeconds} s.");
            }

            var text = await output + await error;
            Assert.True(process.ExitCode == 0 && File.Exists(resultFile),
                $"The child process for '{probeCase}' ended with exit code {process.ExitCode} (0x{process.ExitCode:X}): " +
                text[..Math.Min(text.Length, 1500)]);
            return await File.ReadAllTextAsync(resultFile, cancellationToken);
        }
        finally
        {
            File.Delete(resultFile);
        }
    }

    /// <summary>The case the parent asked for; only set in the child.</summary>
    public static string Case => Environment.GetEnvironmentVariable(CaseVariable)
                                 ?? throw new InvalidOperationException("Only runs as the child of another test.");

    /// <summary>Hands the outcome to the parent.</summary>
    public static void Report(string outcome) =>
        File.WriteAllText(Environment.GetEnvironmentVariable(ResultVariable)!, outcome);
}

/// <summary>
///     The tests that start child processes run after the others and one at a time, so that they do not take processor time
///     from tests that measure it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ChildProcessCollection
{
    /// <summary>Collection name.</summary>
    public const string Name = "Child processes";
}
