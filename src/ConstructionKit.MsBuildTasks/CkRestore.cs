using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.ModelCatalogs;
using Microsoft.Build.Framework;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// ReSharper disable UnusedAutoPropertyAccessor.Global
// ReSharper disable AutoPropertyCanBeMadeGetOnly.Global
// ReSharper disable MemberCanBePrivate.Global

namespace Meshmakers.Octo.ConstructionKit.MsBuildTasks;

/// <summary>
/// Restores a construction kit using msbuild
/// </summary>
public class CkRestore : Microsoft.Build.Utilities.Task, ICancelableTask
{
    // AB#9388: canceled by MSBuild (Ctrl+C, build abort); the running work observes it together with the time limit.
    private readonly CancellationTokenSource _buildCancellation = new();

    /// <inheritdoc />
    public void Cancel() => _buildCancellation.Cancel();

    /// <summary>
    ///     Time limit of the task's work (catalog refresh included); tests shorten it. Not an MSBuild parameter.
    /// </summary>
    internal TimeSpan TaskTimeout { get; set; } = CatalogTaskRunner.DefaultTimeout;

    /// <summary>
    ///     Replaces the clock of <see cref="TaskTimeout" />: the time limit is reached when this token is canceled. Tests
    ///     only; not an MSBuild parameter.
    /// </summary>
    internal CancellationToken? TimeLimitOverride { get; set; }

    /// <summary>
    /// A list of folders containing construction kits
    /// </summary>
    [Required]
    public ITaskItem[] ConstructionKitModelConfigFiles { get; set; } = null!;

    /// <summary>
    /// When a directory defined, a cache files are created containing all dependencies
    /// </summary>
    public string? CacheFilePath { get; set; }

    /// <summary>
    /// Gets or sets the output path
    /// </summary>
    [Required]
    public string OutputPath { get; set; } = null!;

    /// <summary>
    /// When true, the local catalog is enabled.
    /// </summary>
    public bool IsLocalCatalogEnabled { get; set; } = true;

    /// <summary>
    /// Root path of the local file system catalog. When empty, the catalog stays at its
    /// default location (~/.octo/local-catalog).
    /// </summary>
    public string? LocalCatalogRootPath { get; set; }

    /// <summary>
    /// When true, the public GitHub catalog is consulted during dependency resolution.
    /// </summary>
    public bool IsPublicGitHubCatalogEnabled { get; set; } = true;

    /// <summary>
    /// AB#6719 (MSBuild property <c>OctoCkCatalogApiReads</c>): <c>Auto</c> (default; API reads on a CI build only),
    /// <c>Enabled</c> or <c>Disabled</c>. A token alone does not make a local build read through the GitHub API.
    /// </summary>
    public string? CatalogApiReads { get; set; }

    /// <summary>
    /// When true, the private GitHub catalog is consulted during dependency resolution.
    /// </summary>
    public bool IsPrivateGitHubCatalogEnabled { get; set; } = true;

    /// <summary>
    /// Repository owner of the PRIVATE GitHub catalog. Empty keeps the compiled-in default.
    /// </summary>
    /// <remarks>
    /// AB#5412: the private catalog slot is lane-scoped, see
    /// <see cref="PrivateGitHubCatalogCoordinates" />. Set as a group from the pipeline
    /// (OctoPrivateGitHubCatalogOwner / ...RepositoryName / ...Branch / ...PagesUri); a partial set is
    /// accepted and merges with the defaults, which is only ever useful for a branch override.
    /// </remarks>
    public string? PrivateGitHubCatalogOwner { get; set; }

    /// <summary>
    /// Repository name of the PRIVATE GitHub catalog. Empty keeps the compiled-in default.
    /// </summary>
    public string? PrivateGitHubCatalogRepositoryName { get; set; }

    /// <summary>
    /// Repository branch of the PRIVATE GitHub catalog. Empty keeps the compiled-in default.
    /// </summary>
    public string? PrivateGitHubCatalogBranch { get; set; }

    /// <summary>
    /// GitHub Pages URI the PRIVATE GitHub catalog is READ from. Empty keeps the compiled-in default.
    /// Publishes always go through the GitHub API, so a wrong value here fails reads, not writes.
    /// </summary>
    public string? PrivateGitHubCatalogPagesUri { get; set; }

    /// <summary>
    /// A list of compiled models that has been generated
    /// </summary>
    [Output]
    public string[] CompiledModelFiles { get; set; } = null!;

    /// <summary>
    /// A list of cache files that has been generated
    /// </summary>
    [Output]
    public string[] CacheFiles { get; set; } = null!;

    public override bool Execute()
    {
        // AB#5412: fail before anything touches a catalog — an unexpanded macro must never be
        // mistaken for a repository name.
        if (!PrivateGitHubCatalogCoordinates.Validate(PrivateGitHubCatalogOwner,
                PrivateGitHubCatalogRepositoryName, PrivateGitHubCatalogBranch, PrivateGitHubCatalogPagesUri,
                out var coordinateError))
        {
            Log.LogError(coordinateError);
            return false;
        }

        var services = new ServiceCollection();
        services.AddLogging(loggingBuilder =>
        {
            loggingBuilder.ClearProviders();
            loggingBuilder.SetMinimumLevel(LogLevel.Trace);
        });
        services.AddConstructionKit();

        services.Configure<LocalFileSystemCatalogOptions>(options =>
        {
            options.IsEnabled = IsLocalCatalogEnabled;
            options.ApplyRootPath(LocalCatalogRootPath);
        });

        services.Configure<PublicGitHubCatalogOptions>(options =>
        {
            options.IsEnabled = IsPublicGitHubCatalogEnabled;
            ApplyApiReads(options);
        });

        services.Configure<PrivateGitHubCatalogOptions>(options =>
        {
            options.IsEnabled = IsPrivateGitHubCatalogEnabled;
            ApplyApiReads(options);
            PrivateGitHubCatalogCoordinates.Apply(options, PrivateGitHubCatalogOwner,
                PrivateGitHubCatalogRepositoryName, PrivateGitHubCatalogBranch, PrivateGitHubCatalogPagesUri);
        });

        var serviceProvider = services.BuildServiceProvider();

        var catalogService = serviceProvider.GetRequiredService<ICatalogService>();

        var localCatalogOptions =
            serviceProvider.GetRequiredService<IOptions<LocalFileSystemCatalogOptions>>().Value;
        Log.LogMessage(MessageImportance.High,
            "Local file system catalog root: '{0}' (enabled: {1})",
            localCatalogOptions.RootPath, localCatalogOptions.IsEnabled);

        // AB#5412: restore resolves dependencies from the private catalog too, so its identity belongs
        // in the log — the lane reads a different repository than main under the same catalog name.
        var privateCatalogOptions = serviceProvider.GetRequiredService<IOptions<PrivateGitHubCatalogOptions>>().Value;
        Log.LogMessage(MessageImportance.High, "Private GitHub catalog: {0} (enabled: {1})",
            PrivateGitHubCatalogCoordinates.Describe(privateCatalogOptions), privateCatalogOptions.IsEnabled);

        var compiledModelFiles = new List<string>();
        var cacheFiles = new List<string>();
        // See CkCompile.Execute for the rationale on this fail-fast.
        var taskTimeout = TaskTimeout;
        try
        {
            var outcome = CatalogTaskRunner.Run(async cancellationToken =>
            {
                foreach (var item in ConstructionKitModelConfigFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var operationResult = new OperationResult();
                    try
                    {
                        var ckModelConfigFilePath = item.GetMetadata("FullPath");

                        if (File.Exists(ckModelConfigFilePath))
                        {
                            Log.LogMessage(MessageImportance.High, "Refreshing construction kit model library cache");
                            await CatalogTaskRunner.RefreshAllCatalogCachesAsync(catalogService, cancellationToken);

                            Log.LogMessage(MessageImportance.High,
                                "Restoring construction kit model libraries in '{0}'",
                                ckModelConfigFilePath);
                            var compileResult = await catalogService.RestoreConstructionKitModelsAsync(
                                ckModelConfigFilePath,
                                OutputPath, CacheFilePath, operationResult);
                            if (operationResult.HasErrors || operationResult.HasFatalErrors)
                            {
                                Log.LogError("Error restoring model \'{FilePath}\'", ckModelConfigFilePath);
                                LogOperationResults(operationResult);
                                return;
                            }

                            foreach (var result in compileResult)
                            {
                                compiledModelFiles.Add(result.CompiledModelFile);
                                if (result.CompiledModelCacheFilePath != null)
                                {
                                    cacheFiles.Add(result.CompiledModelCacheFilePath);
                                }
                            }
                        }

                        Log.LogMessage(MessageImportance.Normal, "Finished");
                    }
                    catch (CompilerException)
                    {
                        // Left blank intentionally
                    }
                    finally
                    {
                        LogOperationResults(operationResult);
                    }
                }
            }, taskTimeout, CatalogTaskRunner.DefaultGrace, _buildCancellation.Token, TimeLimitOverride);
            if (!CatalogTaskRunner.Report(Log, outcome, "restore", taskTimeout))
            {
                return false;
            }

            CompiledModelFiles = compiledModelFiles.ToArray();
            CacheFiles = cacheFiles.ToArray();
        }
        catch (AggregateException ae) when (CatalogTaskRunner.FindCatalogRequestTimeout(ae) is { } catalogTimeout)
        {
            // AB#9388: a catalog accepted the connection and did not answer; the message names catalog and URL.
            Log.LogError(catalogTimeout.Message);
            return false;
        }
        catch (AggregateException ae)
            when (ae.GetBaseException() is TaskCanceledException or OperationCanceledException)
        {
            Log.LogError(
                "Construction kit restore was canceled — likely an HttpClient timeout against a remote " +
                "catalog (PublicGitHub/PrivateGitHub). Verify network connectivity to api.github.com and " +
                "that OctoPrivateGitHubApiKey / OctoPublicGitHubApiKey are not rate-limited.");
            return false;
        }
        catch (Exception ex) when (FindRateLimit(ex) is { } rateLimit)
        {
            Log.LogError("{0} Local builds need no GitHub token (OctoCkCompatibilityBaseline=Local, " +
                         "OctoCkCatalogApiReads=Disabled); on CI wait for the reset or use another token.",
                rateLimit.Message);
            return false;
        }
        catch (Exception ex)
        {
            // This logging helper method is designed to capture and display information
            // from arbitrary exceptions in a standard way.
            Log.LogErrorFromException(ex, showStackTrace: true);
            return false;
        }

        return !Log.HasLoggedErrors;
    }

    /// <summary>
    ///     AB#6719: the GitHub API limit is exhausted: the build stops at once with the reset time instead of waiting for the
    ///     task timeout.
    /// </summary>
    private void ApplyApiReads(GitHubCatalogOptions options)
    {
        if (GitHubCatalogOptions.ParseApiReads(CatalogApiReads) is { } mode)
        {
            options.ApiReads = mode;
        }
    }

    private static GitHubRateLimitExhaustedException? FindRateLimit(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is GitHubRateLimitExhaustedException rl)
            {
                return rl;
            }

            if (e is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    var found = FindRateLimit(inner);
                    if (found != null)
                    {
                        return found;
                    }
                }
            }
        }

        return null;
    }

    private void LogOperationResults(OperationResult operationResult)
    {
        foreach (var operationResultMessage in operationResult.Messages)
        {
            switch (operationResultMessage.MessageLevel)
            {
                case MessageLevel.FatalError:
                case MessageLevel.Error:
                    Log.LogError(null, operationResultMessage.MessageNumber.ToString(), null,
                        operationResultMessage.Location, 0, 0, 0, 0,
                        operationResultMessage.MessageText);
                    break;
                case MessageLevel.Warning:
                    Log.LogWarning(null, operationResultMessage.MessageNumber.ToString(), null,
                        operationResultMessage.Location, 0, 0, 0, 0,
                        operationResultMessage.MessageText);
                    break;
                default:
                    Log.LogMessage(null, operationResultMessage.MessageNumber.ToString(), null,
                        operationResultMessage.Location, 0, 0, 0, 0,
                        MessageImportance.High,
                        operationResultMessage.MessageText, null);
                    break;
            }
        }
    }
}