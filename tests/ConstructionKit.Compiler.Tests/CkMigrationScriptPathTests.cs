using System.Collections.Concurrent;
using System.Diagnostics;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.ConstructionKit.Compiler.Tests;

/// <summary>The script references of <c>migration-meta.yaml</c> stay inside the migrations folder.</summary>
public sealed class CkMigrationScriptPathTests : IDisposable
{
    private const int Refused = 185;
    private const int NotFound = 64;
    private const int ReferencesOmitted = 188;

    private const string Script =
        """
        sourceVersion: "1.0.0"
        targetVersion: "2.0.0"
        steps:
          - stepId: step-1
            action: Transform
            target:
              ckTypeId: "${System}/Entity"
            transform:
              type: RenameAttribute
              sourceAttribute: OldName
              targetAttribute: Name
        """;

    private readonly CollectedLog _log = new();
    private readonly CkCompileFixture _fixture;
    private readonly string _source;
    private readonly string _migrations;
    private readonly string _outside;

    public CkMigrationScriptPathTests()
    {
        _fixture = new CkCompileFixture(s => s.AddLogging(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(_log)));
        _source = _fixture.WriteSystemModel("2.0.0");
        _migrations = Path.Combine(_source, "migrations");
        _outside = Path.Combine(_fixture.Root, "outside");
        Directory.CreateDirectory(_migrations);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose() => _fixture.Dispose();

    private void WriteMeta(params string[] scriptPaths) => File.WriteAllText(Path.Combine(_migrations, "migration-meta.yaml"),
        "ckModelId: System-2.0.0\nmigrations:\n" + string.Concat(scriptPaths.Select((p, i) =>
            $"  - fromVersion: \"1.0.{i}\"\n    toVersion: \"2.0.0\"\n    scriptPath: '{p.Replace("'", "''")}'\n")));

    private async Task<(CkCompiledModelRoot? Model, List<OperationMessage> Messages)> CompileAsync(params string[] scriptPaths)
    {
        WriteMeta(scriptPaths);
        var result = new OperationResult();
        CkCompiledModelRoot? model = null;
        try
        {
            model = await _fixture.Services.GetRequiredService<ICompilerService>().CompileInMemoryAsync(_source, result);
        }
        catch (CompilerException)
        {
            // The messages say why.
        }

        return (model, result.Messages.ToList());
    }

    private async Task<OperationMessage> AssertRefusedAsync(string scriptPath)
    {
        var (model, messages) = await CompileAsync(scriptPath);

        Assert.Null(model);
        var message = Assert.Single(messages);
        Assert.Equal(Refused, message.MessageNumber);
        Assert.Equal(MessageLevel.Error, message.MessageLevel);
        Assert.EndsWith("migration-meta.yaml", message.Location);
        return message;
    }

    /// <summary>A reference outside the folder is refused without opening the file.</summary>
    [Fact]
    public async Task ExistingFileOutsideTheFolder_IsRefusedWithoutOpeningIt()
    {
        var target = Path.Combine(_outside, "script.yaml");
        var references = new[] { "../../../outside/script.yaml", target };
        var texts = new List<string>();
        await File.WriteAllTextAsync(target, Script, TestContext.Current.CancellationToken);

        // The file is in use meanwhile.
        await using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            foreach (var reference in references)
            {
                texts.Add((await AssertRefusedAsync(reference)).MessageText);
            }
        }

        File.Delete(target);
        foreach (var (reference, text) in references.Zip(texts))
        {
            Assert.Equal(text, (await AssertRefusedAsync(reference)).MessageText);
        }

        Assert.DoesNotContain(_fixture.Root, texts[0]);
    }

    /// <summary>A reference outside the folder gives one message, the same for every file.</summary>
    [Theory]
    [InlineData("entry-1")]
    [InlineData("name: entry-1\nother: 1")]
    [InlineData("name: [entry-1")]
    public async Task ReferenceOutsideTheFolder_GivesOneMessageWithAnyFileThere(string content)
    {
        var target = Path.Combine(_outside, "data.txt");
        await File.WriteAllTextAsync(target, content, TestContext.Current.CancellationToken);

        foreach (var reference in new[] { "../../../outside/data.txt", target })
        {
            var (_, messages) = await CompileAsync(reference);

            Assert.DoesNotContain(messages, m => m.ToString().Contains("entry-1"));
            Assert.DoesNotContain(_log.Lines, l => l.Contains("entry-1"));
            Assert.Equal(Refused, Assert.Single(messages).MessageNumber);
        }

        Assert.NotEmpty(_log.Lines);
    }

    /// <summary>A pipe is refused without opening it.</summary>
    [Fact]
    public async Task SpecialFile_IsRefusedWithoutOpeningIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs mkfifo.");
        var pipe = Path.Combine(_outside, "pipe");
        using (var process = Process.Start("mkfifo", [pipe]))
        {
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, process.ExitCode);
        }

        await Task.Run(() => AssertRefusedAsync(pipe), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("../script", Refused, 100, 0)]
    [InlineData("../script", Refused, 103, 3)]
    [InlineData("script", NotFound, 100, 0)]
    [InlineData("script", NotFound, 103, 3)]
    public async Task ManyUnusableReferences_AreListedUpToTheLimit(string name, int number, int references, int omitted)
    {
        var (model, messages) = await CompileAsync([.. Enumerable.Range(0, references).Select(i => $"{name}{i}.yaml")]);

        Assert.Null(model);
        Assert.Equal(100, messages.Count(m => m.MessageNumber == number));
        Assert.Equal(omitted == 0 ? 100 : 101, messages.Count);
        if (omitted > 0)
        {
            var last = messages[^1];
            Assert.Equal((ReferencesOmitted, MessageLevel.Error), (last.MessageNumber, last.MessageLevel));
            Assert.Equal($"{omitted}", last.Parameters["omitted"]);
        }
    }

    [Fact]
    public async Task LongPathOfAMissingFile_IsShortenedInTheMessage()
    {
        var (_, messages) = await CompileAsync(string.Join('/', Enumerable.Repeat("folder", 100)) + "/script.yaml");

        var message = Assert.Single(messages);
        Assert.Equal(NotFound, message.MessageNumber);
        Assert.InRange(message.Location!.Length, 500, 540);
    }

    [Theory]
    [InlineData(1024, NotFound)]
    [InlineData(1025, Refused)]
    public async Task ReferenceUpToTheLongestLength_IsFollowed(int length, int number)
    {
        var (_, messages) = await CompileAsync(string.Concat(Enumerable.Repeat("a/", length / 2)).PadRight(length, 'b')[..^1] + "b");

        Assert.Equal(number, Assert.Single(messages).MessageNumber);
    }

    [Fact]
    public async Task VeryLongReference_IsRefusedAtOnce()
    {
        var scriptPath = string.Concat(Enumerable.Repeat("a/", 1_000_000)) + "b";

        var message = await Task.Run(() => AssertRefusedAsync(scriptPath), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.InRange(message.MessageText.Length, 500, 800);
    }

    [Theory]
    [InlineData("/data/script.yaml")]
    [InlineData("//server/share/script.yaml")]
    [InlineData(@"\data\script.yaml")]
    [InlineData(@"\\server\share\script.yaml")]
    [InlineData(@"\\?\C:\data\script.yaml")]
    [InlineData(@"\\.\pipe\name")]
    [InlineData(@"C:\data\script.yaml")]
    [InlineData("C:/data/script.yaml")]
    [InlineData("C:script.yaml")]
    [InlineData("..")]
    [InlineData("../script.yaml")]
    [InlineData(@"..\script.yaml")]
    [InlineData("sub/../../script.yaml")]
    [InlineData(@"sub\..\..\script.yaml")]
    [InlineData(@"sub/..\../script.yaml")]
    [InlineData("sub/../script.yaml")]
    [InlineData("./script.yaml")]
    [InlineData(".. /script.yaml")]
    [InlineData("sub/.../script.yaml")]
    [InlineData("sub//script.yaml")]
    [InlineData("script.yaml:stream")]
    [InlineData("script.yaml.")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("/dev/null")]
    [InlineData("NUL")]
    [InlineData("con.yaml")]
    [InlineData("sub/COM1.yaml")]
    public async Task ReferenceOutsideTheFolder_IsRefusedOnEveryPlatform(string scriptPath)
    {
        // Scripts in the folder and next to it.
        await File.WriteAllTextAsync(Path.Combine(_migrations, "script.yaml"), Script, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(_source, "script.yaml"), Script, TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(_migrations, "sub"));

        var message = await AssertRefusedAsync(scriptPath);

        Assert.Contains($"'{scriptPath}'", message.MessageText);
        Assert.DoesNotContain(_fixture.Root, message.MessageText);
    }

    [Theory]
    [InlineData("script.yaml", "script.yaml")]
    [InlineData("sub/script.yaml", "sub/script.yaml")]
    [InlineData(@"sub\script.yaml", "sub/script.yaml")]
    [InlineData(@"sub/deep\script.yaml", "sub/deep/script.yaml")]
    [InlineData("1.0.0-to-2.0.0..final.yaml", "1.0.0-to-2.0.0..final.yaml")]
    [InlineData("console.yaml", "console.yaml")]
    public async Task ScriptInsideTheFolder_IsEmbedded(string scriptPath, string file)
    {
        var path = Path.Combine(_migrations, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, Script, TestContext.Current.CancellationToken);

        var (model, messages) = await CompileAsync(scriptPath);

        Assert.DoesNotContain(messages, m => m.MessageLevel is MessageLevel.Error or MessageLevel.FatalError);
        Assert.Single(model!.Migrations!.Scripts);
        Assert.Equal(scriptPath, model.Migrations.Meta.Migrations.Single().ScriptPath);
    }

    /// <summary>The link decides, wherever it stands in the path and whether or not the rest of the path exists.</summary>
    [Theory]
    [InlineData("link.yaml", "link.yaml", "outside/script.yaml")]
    [InlineData("link", "link/script.yaml", "outside")]
    [InlineData("link", "link/missing/script.yaml", "outside")]
    [InlineData("link", "link/missing/deeper/script.yaml", "outside")]
    [InlineData("sub/link", "sub/link/missing/script.yaml", "outside")]
    [InlineData("link", "link/script.yaml", "missing")]
    [InlineData("link.yaml", "link.yaml", "missing.yaml")]
    public async Task LinkInsideTheFolder_IsRefused(string link, string scriptPath, string linkTarget)
    {
        var linkPath = Path.Combine(_migrations, link);
        var targetPath = Path.Combine(_fixture.Root, linkTarget);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        await File.WriteAllTextAsync(Path.Combine(_outside, "script.yaml"), Script, TestContext.Current.CancellationToken);
        try
        {
            if (link.EndsWith(".yaml", StringComparison.Ordinal))
            {
                File.CreateSymbolicLink(linkPath, targetPath);
            }
            else
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
            }
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Links need a privilege on this Windows machine.");
        }

        await AssertRefusedAsync(scriptPath);
    }

    private sealed class CollectedLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
