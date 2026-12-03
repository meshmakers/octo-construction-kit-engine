using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Meshmakers.Octo.Runtime.Engine.AuditTrails;

/// <summary>
///     The counter of the stored-type step (AB#10489): every non-system write it refuses, by write path and reason. It
///     lives on the data-permission meter (<see cref="DataPermissionAudit.MeterName" />), which every host already
///     registers with its meter provider (octo-common-services <c>ObservabilityBuilder</c>).
/// </summary>
/// <remarks>
///     The labels are bounded: <c>path</c> and <c>reason</c> only. No tenant, subject, type or rtId is a label, so a
///     caller who probes many ids cannot grow the series.
/// </remarks>
public static class StoredTypeWriteRefusals
{
    /// <summary>Name of the refusal counter.</summary>
    public const string MetricName = "octo.datapermissions.stored_type.refusals";

    private static readonly Meter Meter = new(DataPermissionAudit.MeterName, "1.0.0");

    /// <summary>
    ///     Incremented on every write the stored-type step refuses. Tags: <c>path</c> (<see cref="Paths" />) and
    ///     <c>reason</c> (<see cref="Reasons" />).
    /// </summary>
    public static readonly Counter<long> Refusals = Meter.CreateCounter<long>(
        MetricName,
        unit: "{refusal}",
        description: "Count of non-system writes refused because a target is stored as another type or names no type.");

    /// <summary>The write paths of the <c>path</c> tag.</summary>
    public static class Paths
    {
        /// <summary>The write funnel (update, replace, delete, association changes).</summary>
        public const string WriteFunnel = "write_funnel";

        /// <summary>The bulk import of entities or associations on a caller-scoped session.</summary>
        public const string BulkImport = "bulk_import";

        /// <summary>The caller path of the RT import.</summary>
        public const string RtImport = "rt_import";

        /// <summary>
        ///     The graph validation of the write funnel: a caller's association end stored as another type, answered
        ///     like a missing end (AB#10499).
        /// </summary>
        public const string GraphValidation = "graph_validation";
    }

    /// <summary>The reasons of the <c>reason</c> tag.</summary>
    public static class Reasons
    {
        /// <summary>The stored record is of a type outside the named type's subtree (or not exactly the named type).</summary>
        public const string AnotherType = "another_type";

        /// <summary>The named type is not in the CK cache.</summary>
        public const string UnknownType = "unknown_type";

        /// <summary>The stored record carries no <c>ckTypeId</c>.</summary>
        public const string UntypedRecord = "untyped_record";

        /// <summary>The write itself names no CK type for an entity or an association end.</summary>
        public const string UntypedTarget = "untyped_target";
    }

    /// <summary>Counts one refusal.</summary>
    public static void Count(string path, string reason)
    {
        Refusals.Add(1, new TagList { { "path", path }, { "reason", reason } });
    }
}
