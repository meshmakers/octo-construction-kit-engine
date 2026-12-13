using System.Reflection;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Engine.Messages;

namespace Meshmakers.Octo.ConstructionKit.Engine.Versioning;

/// <summary>
///     CK v2 (F1.1-S6, AB#5909): the <c>minEngineVersion</c> of compiled models and the check against the running
///     engine.
/// </summary>
public static class CkEngineVersion
{
    /// <summary>
    ///     The lowest engine version that reads <c>ckLanguage: 2</c> and range-retaining models: 3.5.1, the first
    ///     libs release with the full CK v2 Phase 1 reader (AB#6390). 3.5.0 and the 3.4.x line cannot read such
    ///     models and refuse them with message 126. Deterministic (not the compiling engine's own version) so compile
    ///     output does not depend on the build configuration. Models already published with an older value keep it
    ///     (published models are immutable). Raise this value when a later engine adds model features that this
    ///     engine line cannot read.
    /// </summary>
    public const string CkV2MinEngineVersion = "3.5.1";

    /// <summary>
    ///     The lowest engine version that reads a method's <c>replacesGenericCreate</c> flag (AB#7024): the first libs
    ///     release that contains the field. An older engine of the 3.5 line would drop the unknown key silently and
    ///     then serve the generic create of a type that must only be created through its method, so a model that sets
    ///     the flag on any method carries this value as <c>minEngineVersion</c> and older engines refuse it with
    ///     message 126. Models that do not use the flag keep <see cref="CkV2MinEngineVersion" />. <b>Must equal the
    ///     number of the release that first ships the field</b> (the next patch after the last <c>r3.5.x</c> tag at
    ///     merge time); raise it before merging when a release was cut in between.
    /// </summary>
    public const string ReplacesGenericCreateMinEngineVersion = "3.5.34";

    /// <summary>
    ///     The lowest engine version that reads a method result's <c>sensitive</c> marker (AB#7006): the first libs
    ///     release that contains the field. An older engine would drop the unknown key silently and then log, audit and
    ///     trace a secret result, so a model that marks any method result sensitive carries this value as
    ///     <c>minEngineVersion</c> and older engines refuse it with message 126. Models that do not use the marker keep
    ///     their other minimum. <b>Must equal the number of the release that first ships the field</b> (the next patch
    ///     after the last <c>r3.5.x</c> tag at merge time); raise it before merging when a release was cut in between.
    /// </summary>
    public const string SensitiveResultMinEngineVersion = "3.5.36";

    /// <summary>
    ///     The lowest engine version that reads a method's <c>authorization.dataAccess</c> declaration (AB#7036): the
    ///     first libs release that contains the field. An older engine would drop the unknown key silently and treat a
    ///     <c>Read</c> method as <c>Write</c>, so a model that declares any method <c>dataAccess</c> carries this value
    ///     as <c>minEngineVersion</c> and older engines refuse it with message 126. Models that do not use the key keep
    ///     their other minimum. <b>Must equal the number of the release that first ships the field</b> (the next patch
    ///     after the last <c>r3.5.x</c> tag at merge time); raise it before merging when a release was cut in between.
    /// </summary>
    public const string DataAccessMinEngineVersion = "3.5.40";

    /// <summary>
    ///     The lowest engine version that reads a method's caller keys <c>authorization.allowParentTenantAdministration</c>
    ///     and <c>authorization.anyTenantCaller</c>: the first libs release that contains the fields. An older engine would
    ///     drop the unknown keys silently (the method would then refuse the callers the keys admit), so a model that sets
    ///     either key on any method carries this value as <c>minEngineVersion</c> and older engines refuse it with message
    ///     126, which names the cause instead of a silent refusal. Models that do not use the keys keep their other minimum.
    ///     <b>Must equal the number of the release that first ships the fields</b> (the next patch after the last
    ///     <c>r3.5.x</c> tag at merge time); raise it before merging when a release was cut in between.
    /// </summary>
    public const string MethodCallerKeysMinEngineVersion = "3.5.108";

    /// <summary>
    ///     The lowest engine version that reads a method's <c>execution.mode</c> (AB#6925): the first libs release that
    ///     contains the field. An older CK v2 engine would drop the unknown key silently and run an <c>async</c> method
    ///     as a synchronous call, so a model that sets the key on any method (also <c>sync</c>) carries this value as
    ///     <c>minEngineVersion</c> and older engines refuse it with message 126. Models that do not use the key keep
    ///     their other minimum and compile byte-identically. <b>Must equal the number of the release that first ships
    ///     the field</b> (the next patch after the last <c>r3.5.x</c> tag at merge time); raise it before merging when a
    ///     release was cut in between.
    /// </summary>
    public const string ExecutionModeMinEngineVersion = "3.5.67";

    /// <summary>
    ///     The lowest engine version that reads and enforces a type's <c>writeAccess</c> block (AB#8574): the first libs
    ///     release that contains the field. An older engine would drop the unknown key silently and let every caller
    ///     write entities of a type that restricts its writers (fail-open), so a model that declares the block on any type
    ///     carries this value as <c>minEngineVersion</c> and older engines refuse it with message 126. Models that do not
    ///     use the key keep their other minimum and compile byte-identically. <b>Must equal the number of the release
    ///     that first ships the field</b> (the next patch after the last <c>r3.5.x</c> tag at merge time); raise it before
    ///     merging when a release was cut in between.
    /// </summary>
    public const string WriteAccessMinEngineVersion = "3.5.71";

    /// <summary>
    ///     The lowest engine version that enforces a multi-valued owner attribute: an <c>ownerAttributePath</c>
    ///     whose terminal attribute is a StringArray. An older engine compares the owner value as a single string, so it
    ///     would refuse every owner of such a record and, worse, would not apply the owner-set rule of owned-only writers
    ///     (fail-open on the owner list). A model that declares such an owner path on any type carries this value as
    ///     <c>minEngineVersion</c> and older engines refuse it with message 126. Models with String owner paths keep their
    ///     other minimum and compile byte-identically. <b>Must equal the number of the release that first ships the
    ///     rule</b> (the next patch after the last <c>r3.5.x</c> tag at merge time); raise it before merging when a release
    ///     was cut in between.
    /// </summary>
    public const string MultiValuedOwnerMinEngineVersion = "3.5.90";

    private static readonly Version? RunningVersion = ReadRunningVersion(typeof(CkEngineVersion).Assembly);

    // Test seam (AB#6274): never set outside tests, so production always reads RunningVersion.
    private static readonly AsyncLocal<Version?> CurrentOverride = new();

    /// <summary>
    ///     The version of the running engine (major.minor.patch), or <c>null</c> for a main-line build whose version
    ///     is below 1.0 (private-feed builds <c>0.1.YYMM.NNNN</c>); those skip the check (see
    ///     <see cref="IsSatisfiedBy" />). DebugL builds are <c>999.0.0</c> and therefore accept every model. It is
    ///     read patch-exact from the assembly file version, see <see cref="ReadRunningVersion" />.
    /// </summary>
    public static Version? Current => CurrentOverride.Value ?? RunningVersion;

    /// <summary>
    ///     Test seam (AB#6274): makes <see cref="Current" /> return <paramref name="engineVersion" /> for the current
    ///     async flow until the returned scope is disposed, so tests of message 126 behave the same under DebugL
    ///     (<c>999.0.0</c>), private-feed CI builds (<c>0.1.*</c>, where <see cref="Current" /> is otherwise
    ///     <c>null</c>) and release builds (<c>3.x</c>). Production code never calls it.
    /// </summary>
    internal static IDisposable OverrideCurrentForTests(Version engineVersion)
    {
        var previous = CurrentOverride.Value;
        CurrentOverride.Value = Normalize(engineVersion);
        return new RestoreScope(() => CurrentOverride.Value = previous);
    }

    /// <summary>
    ///     The <c>minEngineVersion</c> the compiler writes for a model: <see cref="CkV2MinEngineVersion" /> for a
    ///     <c>ckLanguage: 2</c> or range-retaining model, <see cref="ReplacesGenericCreateMinEngineVersion" /> when a
    ///     method sets <c>replacesGenericCreate</c>, the higher feature minimum when a method marks its result
    ///     <c>sensitive</c>, declares <c>authorization.dataAccess</c>, a caller key or sets <c>execution.mode</c>, or a type declares
    ///     <c>writeAccess</c>, otherwise
    ///     <c>null</c> (v1 output unchanged).
    /// </summary>
    public static string? GetRequiredMinEngineVersion(CkCompiledModelRoot model)
    {
        var baseline = model.EffectiveCkLanguage >= 2 || model.IsRangeRetaining ? CkV2MinEngineVersion : null;
        // AB#7024: a model that uses 'replacesGenericCreate' needs an engine that knows the flag.
        var required = model.Types?.Any(t => t.Methods?.Any(m => m.ReplacesGenericCreate) == true) == true
            ? Max([baseline, ReplacesGenericCreateMinEngineVersion])
            : baseline;
        // AB#7006: a model that marks a method result (type or interface method) sensitive needs an engine that knows it.
        var usesSensitiveResult =
            model.Types?.Any(t => t.Methods?.Any(m => m.Result?.Sensitive == true) == true) == true ||
            model.Interfaces?.Any(i => i.Methods?.Any(m => m.Result?.Sensitive == true) == true) == true;
        required = usesSensitiveResult ? Max([required, SensitiveResultMinEngineVersion]) : required;
        // AB#7036: a model that declares 'authorization.dataAccess' on any method needs an engine that knows it.
        var usesDataAccess =
            model.Types?.Any(t => t.Methods?.Any(m => m.Authorization?.DataAccess != null) == true) == true ||
            model.Interfaces?.Any(i => i.Methods?.Any(m => m.Authorization?.DataAccess != null) == true) == true;
        required = usesDataAccess ? Max([required, DataAccessMinEngineVersion]) : required;
        // AB#6925: a model that sets 'execution.mode' on any method needs an engine that knows it; an older engine
        // would run an async method as sync.
        var usesExecutionMode =
            model.Types?.Any(t => t.Methods?.Any(m => m.Execution?.Mode != null) == true) == true ||
            model.Interfaces?.Any(i => i.Methods?.Any(m => m.Execution?.Mode != null) == true) == true;
        required = usesExecutionMode ? Max([required, ExecutionModeMinEngineVersion]) : required;
        // A model that sets a caller key ('allowParentTenantAdministration', 'anyTenantCaller') on any method needs an
        // engine that knows it.
        var usesCallerKeys =
            model.Types?.Any(t => t.Methods?.Any(UsesCallerKey) == true) == true ||
            model.Interfaces?.Any(i => i.Methods?.Any(UsesCallerKey) == true) == true;
        required = usesCallerKeys ? Max([required, MethodCallerKeysMinEngineVersion]) : required;
        // AB#8574: a model that restricts the writers of any type needs an engine that enforces it; an older engine would
        // ignore the restriction.
        var usesWriteAccess = model.Types?.Any(t => t.WriteAccess != null) == true;
        return usesWriteAccess ? Max([required, WriteAccessMinEngineVersion]) : required;
    }

    private static bool UsesCallerKey(CkMethodDto method) =>
        method.Authorization is { AllowParentTenantAdministration: true } or { AnyTenantCaller: true };

    /// <summary>
    ///     The highest of several <c>minEngineVersion</c> values (<c>null</c> entries ignored; <c>null</c> when none).
    /// </summary>
    public static string? Max(IEnumerable<string?> minEngineVersions) =>
        minEngineVersions.Where(v => v != null && Version.TryParse(v, out _))
            .OrderByDescending(v => Version.Parse(v!))
            .FirstOrDefault();

    /// <summary>
    ///     True when an engine of version <paramref name="engineVersion" /> can read a model with the given
    ///     <c>minEngineVersion</c>. An unparsable value is treated as not satisfied (fail closed).
    ///     <b>Defined rule for the main line (AB#6390):</b> an unknown engine version (<c>null</c>) and an engine
    ///     below 1.0 (main-line private-feed builds <c>0.1.YYMM.NNNN</c>) skip the check: that line carries no number
    ///     comparable with the release line (3.5.1); it is covered by the main-line floor of the engine inventory
    ///     and by rebuilt images.
    /// </summary>
    public static bool IsSatisfiedBy(string? minEngineVersion, Version? engineVersion)
    {
        if (minEngineVersion == null || engineVersion == null || engineVersion.Major < 1)
        {
            return true;
        }

        return Version.TryParse(minEngineVersion, out var required) &&
               Normalize(engineVersion).CompareTo(Normalize(required)) >= 0;
    }

    /// <summary>
    ///     Message 126 when the running engine is older than the model's <c>minEngineVersion</c>.
    /// </summary>
    /// <returns>True when the model can be read.</returns>
    public static bool CheckModel(CkModelRootBase model, string? location, OperationResult operationResult,
        Version? engineVersion = null)
    {
        if (model is not CkCompiledModelRoot { MinEngineVersion: { } minEngineVersion })
        {
            return true;
        }

        var running = engineVersion ?? Current;
        if (IsSatisfiedBy(minEngineVersion, running))
        {
            return true;
        }

        operationResult.AddMessage(MessageCodes.CkModelRequiresNewerEngine(location, model.ModelId, minEngineVersion,
            running?.ToString(3) ?? "unknown"));
        return false;
    }

    private sealed class RestoreScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0));

    /// <summary>
    ///     Reads the engine version patch-exact (AB#6390). The pipeline stamps the AssemblyVersion as
    ///     <c>Major.Minor.0.0</c> (<c>set-version.yml</c>), so it cannot tell 3.5.0 from 3.5.2; the
    ///     <c>AssemblyFileVersion</c> carries the full <c>Major.Minor.Patch.Revision</c> (<c>$(BuildNumberLong)</c>,
    ///     e.g. <c>3.5.2.0</c> on an <c>r3.5.2</c> build, <c>0.1.2610.9010</c> on main). It is preferred over the
    ///     <c>AssemblyInformationalVersion</c> because it is always purely numeric (no <c>-branch</c> slug of test
    ///     builds, no <c>+sourcelink</c> hash). Order: file version, informational version (suffixes stripped),
    ///     assembly version. A missing or unparsable value falls through to the next; the engine never throws.
    /// </summary>
    internal static Version? ReadRunningVersion(Assembly assembly)
    {
        var version = TryParseEngineVersion(assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version)
                      ?? TryParseEngineVersion(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                          ?.InformationalVersion)
                      ?? TryParseEngineVersion(assembly.GetName().Version?.ToString());
        return version == null || version.Major < 1 ? null : version;
    }

    /// <summary>
    ///     Parses <c>3.5.2</c>, <c>3.5.2.0</c>, <c>3.5.2-rc1</c> and <c>3.5.2.0+sha</c> to <c>3.5.2</c>; <c>null</c>
    ///     when the text is not a version with at least major.minor.
    /// </summary>
    internal static Version? TryParseEngineVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var end = text!.IndexOfAny(new[] { '+', '-' });
        var numeric = end >= 0 ? text.Substring(0, end) : text;
        return Version.TryParse(numeric.Trim(), out var version) ? Normalize(version) : null;
    }
}
