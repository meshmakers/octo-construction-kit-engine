using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.RuleEngine;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Meshmakers.Octo.Runtime.Engine.CkModelMigrations;
using Meshmakers.Octo.Runtime.Engine.Configuration.DependencyInjection;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.RuleEngine;
using Meshmakers.Octo.Runtime.Engine.Secrets;
using Meshmakers.Octo.Runtime.Engine.Security;
using Meshmakers.Octo.Runtime.Engine.Serialization;
using Meshmakers.Octo.Runtime.Engine.StreamData;
using Meshmakers.Octo.Runtime.Engine.TransportContainer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods for adding Ck model compiler services to the DI container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Adds Ck model compiler services to the DI container.
    /// </summary>
    /// <param name="services"></param>
    /// <returns></returns>
    public static IRuntimeEngineBuilder AddRuntimeEngine(
        this IServiceCollection services)
    {
        // Runtime needs as base the construction kit
        services.AddConstructionKit();

        // Adding serializers
        services.AddTransient<IRtSerializer, RtYamlSerializer>();
        services.AddTransient<IRtYamlSerializer, RtYamlSerializer>();
        services.AddTransient<IRtJsonSerializer, RtJsonSerializer>();
        services.AddTransient<IRtSchemaValidator, RtSchemaValidator>();

        // Add rule engine
        services.AddTransient<IEntityRuleEngine, EntityRuleEngine>();
        services.AddTransient<IGraphRuleEngine, GraphRuleEngine>();

        // Data-level permissions (AB#4972/AB#4973): per-tenant policy-table resolver (TTL-cached)
        // and the caller-specific read-filter factory. The resolver also carries the default writer rule
        // (DataPermissions:DefaultWriters, AuditOnly unless the host configures it).
        services.AddOptions<RtDefaultWriteOptions>()
            .Configure<IServiceProvider>((options, serviceProvider) =>
                serviceProvider.GetService<IConfiguration>()?.GetSection(RtDefaultWriteOptions.SectionName)
                    .Bind(options));
        // AB#10501: the default reader rule (DataPermissions:DefaultReaders, AuditOnly unless the host configures it),
        // read by the read-filter factory.
        services.AddOptions<RtDefaultReadOptions>()
            .Configure<IServiceProvider>((options, serviceProvider) =>
                serviceProvider.GetService<IConfiguration>()?.GetSection(RtDefaultReadOptions.SectionName)
                    .Bind(options));
        services.TryAddSingleton<IDataPermissionResolver, DataPermissionResolver>();
        services.TryAddSingleton<IDataSecurityFilterFactory, DataSecurityFilterFactory>();
        services.TryAddSingleton<IRtDataPermissionEvaluator>(sp => new RtDataPermissionEvaluator(
            sp.GetRequiredService<IDataPermissionResolver>(), sp.GetRequiredService<ICkCacheService>(),
            sp.GetService<AggregatingAuditEventSink>()));

        // Secret attribute key ring (AB#5528, concept §3.5): bound from SecretEncryption in the
        // host configuration, so every engine host gets it. Without keys the host still starts;
        // encrypting/decrypting then throws SecretEncryptionNotConfiguredException. IConfiguration
        // is optional on purpose: tools like the CK compiler register no configuration.
        services.AddOptions<SecretEncryptionOptions>()
            .Configure<IServiceProvider>((options, serviceProvider) =>
            {
                var configuration = serviceProvider.GetService<IConfiguration>();
                configuration?.GetSection(SecretEncryptionOptions.SectionName).Bind(options);
                // Key ids are matched case-insensitively whatever dictionary the binder produced.
                options.Keys = new Dictionary<string, string>(options.Keys ?? new Dictionary<string, string>(),
                    StringComparer.OrdinalIgnoreCase);
            });
        services.TryAddSingleton<ISecretAttributeProtector, SecretAttributeProtector>();
        // Streaming file encryption with the same key ring (AB#5559): pre-sweep and tenant dumps (.octoenc).
        services.TryAddSingleton<ISecretFileProtector, SecretFileProtector>();
        // Secret write step (AB#5532, concept §3.6) used by BulkRtMutation and the paths that bypass it,
        // and the sweep service (verify / encrypt / reprotect / clear unknown kid / emergency decrypt).
        services.TryAddSingleton<ISecretWriteNormalizer, SecretWriteNormalizer>();
        services.TryAddTransient<ISecretMaintenanceService, SecretMaintenanceService>();
        services.TryAddTransient<ISecretInventoryService, SecretInventoryService>();

        // Implementation of bulk operations
        services.AddTransient<IBulkRtMutation, BulkRtMutation>();
        services.AddTransient<IImportRtModelCommand, ImportRtModelCommand>();
        // The blueprint services take a new import command for every import: one command holds the state of the
        // import running on it, and one blueprint service applies blueprints to several tenants at the same time.
        services.TryAddTransient<Func<IImportRtModelCommand>>(sp => sp.GetRequiredService<IImportRtModelCommand>);
        // AB#4772 stage-2: default options keep strict mandatory validation OFF (warn + audit
        // only). Hosts opt in by registering a bound instance (e.g. from the Import config
        // section — Import:StrictMandatoryValidation).
        services.TryAddSingleton<RtImportOptions>();

        // Add converters
        services.AddTransient<IRtEntityToTcDtoConverter, RtEntityToTcDtoConverter>();

        // Blueprint services
        services.AddSingleton<ITenantBlueprintHistory, InMemoryTenantBlueprintHistory>();
        services.AddSingleton<ITenantBlueprintInstallations, InMemoryTenantBlueprintInstallations>();
        // AB#11302: the backups live in the tenant itself; no store of another assembly is needed.
        services.AddOptions<BlueprintSnapshotOptions>()
            .Configure<IServiceProvider>((options, serviceProvider) =>
                serviceProvider.GetService<IConfiguration>()?.GetSection(BlueprintSnapshotOptions.SectionName)
                    .Bind(options));
        services.TryAddTransient<IBlueprintSnapshotStore, EntityBlueprintSnapshotStore>();
        services.AddTransient<IBlueprintService, BlueprintService>();
        services.AddTransient<IBlueprintDependencyResolver, BlueprintDependencyResolver>();
        services.AddTransient<IBlueprintMigrationExecutor, BlueprintMigrationExecutor>();
        services.AddTransient<IBlueprintMigrationParser, BlueprintMigrationParser>();
        services.TryAddSingleton<IBlueprintNotifications, LoggingBlueprintNotifications>();

        // Blueprint variable resolution (overridable via TryAdd — services that need a richer
        // provider, e.g. one that surfaces chart names or feature flags, can register their own
        // IBlueprintVariableProvider before calling AddRuntimeEngine and win the registration.)
        services.AddOptions<OctoBlueprintVariablesOptions>();
        services.TryAddTransient<IBlueprintVariableProvider, DefaultBlueprintVariableProvider>();

        // CK model migration services
        services.AddSingleton<IRuntimeRepositoryProvider, RuntimeRepositoryProvider>();

        // Migration content providers (aggregate by default, allows adding multiple sources)
        services.AddSingleton<CompiledModelCkMigrationContentProvider>();
        services.AddSingleton<FileSystemCkMigrationContentProvider>();
        services.AddSingleton<EmbeddedCkMigrationContentProvider>();
        services.AddSingleton<ICkMigrationContentProvider>(sp =>
        {
            var aggregate = new AggregateCkMigrationContentProvider(
                sp.GetRequiredService<ILogger<AggregateCkMigrationContentProvider>>());

            // Add compiled model migrations first (highest priority, populated during import)
            aggregate.AddProvider(sp.GetRequiredService<CompiledModelCkMigrationContentProvider>());
            // Then embedded resources (NuGet package references)
            aggregate.AddProvider(sp.GetRequiredService<EmbeddedCkMigrationContentProvider>());
            // Then file system as fallback (local dev)
            aggregate.AddProvider(sp.GetRequiredService<FileSystemCkMigrationContentProvider>());

            return aggregate;
        });

        services.AddTransient<ICkModelMigrationService, CkModelMigrationService>();
        services.AddTransient<ICkModelUpgradeService, CkModelUpgradeService>();

        // Audit-trail sink (WI #3324 follow-up). Every typed audit-trail interface below is
        // implemented by a Forwarding* class that translates its calls into a generic
        // AuditEvent and publishes through IAuditEventSink. Hosts that want events to land in
        // the platform event log register a single replacement IAuditEventSink (e.g.
        // EventRepositoryAuditEventSink in octo-common-services) instead of per-interface
        // bridges; that keeps IEventRepository / ISystemContext out of the audit-trail ctor
        // chain and avoids reintroducing the DI bootstrap cycle that bit us when WI #3324
        // landed. TryAdd so test fixtures or hosts can pre-register a substitute (e.g.
        // NoOpAuditEventSink) and have this no-op out.
        services.TryAddSingleton<IAuditEventSink, LoggingAuditEventSink>();

        // AB#7279: repeated AuditOnly data-permission violations (one per repository call, up to a million
        // log lines a day) are aggregated per (tenant, subject, type, action): first occurrence at once, then
        // one summary per window (AuditEventAggregation:Window, default 15 min). The aggregator wraps
        // whatever IAuditEventSink the host registered (log or event store) and is handed only to the
        // publishers of those violations (RtDataPermissionEvaluator here, the tenant repositories in
        // engine-mongodb). It is not registered as IAuditEventSink, so every other audit event and the
        // host's sink type stay untouched. A singleton: the container disposes it on shutdown, which
        // publishes the pending summaries.
        services.AddOptions<AuditEventAggregationOptions>()
            .Configure<IServiceProvider>((options, serviceProvider) =>
                serviceProvider.GetService<IConfiguration>()?.GetSection(AuditEventAggregationOptions.SectionName)
                    .Bind(options));
        services.TryAddSingleton(sp => new AggregatingAuditEventSink(
            sp.GetRequiredService<IAuditEventSink>(),
            sp.GetRequiredService<IOptions<AuditEventAggregationOptions>>(),
            sp.GetService<ILogger<AggregatingAuditEventSink>>(),
            sp.GetService<TimeProvider>()));

        // CK model import audit trail (WI #3324). Default forwards every call through
        // IAuditEventSink.
        services.TryAddTransient<ICkModelImportAuditTrail, ForwardingCkModelImportAuditTrail>();

        // RT model import audit trail (AB#4772). Default forwards every call through
        // IAuditEventSink.
        services.TryAddTransient<IRtImportAuditTrail, ForwardingRtImportAuditTrail>();

        // StreamData archive lifecycle. Concept §3, §11. The lifecycle service itself is
        // constructed per-tenant by the host (e.g. Mongo TenantContext) because it requires a
        // tenant id; this registration only wires the audit-trail default, which forwards via
        // IAuditEventSink.
        services.AddTransient<IArchiveAuditTrail, ForwardingArchiveAuditTrail>();

        return new RuntimeEngineBuilder(services);
    }
}