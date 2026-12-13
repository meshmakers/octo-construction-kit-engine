using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.DisplayRules;
using Meshmakers.Octo.ConstructionKit.Engine.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Engine.Messages;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.ConstructionKit.Engine.Resolvers;

/// <summary>
///     Implementation of <see cref="IInheritanceResolver" /> that resolves the inheritance of a compiled model.
/// </summary>
internal class InheritanceResolver : IInheritanceResolver
{
    private readonly ILogger<InheritanceResolver> _logger;

    /// <summary>
    ///     Creates a new instance of the <see cref="InheritanceResolver" /> class.
    /// </summary>
    /// <param name="logger"></param>
    public InheritanceResolver(ILogger<InheritanceResolver> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public CkModelGraph Resolve(CkModelGraph modelGraph, IOriginFileResolver originFileResolver,
        OperationResult operationResult, ISet<CkModelId>? failedModelIds = null)
    {
        _logger.LogDebug("Starting resolving inheritance");

        HashSet<CkId<CkRecordId>> handledRecordHashSet = [];
        HashSet<CkId<CkTypeId>> handledTypesHashSet = [];
        HashSet<CkId<CkTypeId>> failedTypeIds = [];

        foreach (var ckTypeKeyValue in modelGraph.Types)
        {
            _logger.LogDebug("Resolving inheritance for type {CkTypeId}", ckTypeKeyValue.Key);

            if (failedModelIds != null)
            {
                var typeGraph = GetAndUpdateTypeGraphSafe(handledTypesHashSet, failedTypeIds, modelGraph,
                    ckTypeKeyValue.Key, originFileResolver, operationResult, failedModelIds);
                if (typeGraph == null)
                {
                    continue;
                }

                GetDirectedAggregationsAndAttributesSafe(handledTypesHashSet, failedTypeIds, modelGraph,
                    ckTypeKeyValue.Value, originFileResolver, operationResult, failedModelIds);
            }
            else
            {
                GetAndUpdateTypeGraph(handledTypesHashSet, modelGraph, ckTypeKeyValue.Key, originFileResolver,
                    operationResult);
                GetDirectedAggregationsAndAttributes(handledTypesHashSet, modelGraph, ckTypeKeyValue.Value,
                    originFileResolver, operationResult);
            }
        }

        foreach (var ckRecordKeyValue in modelGraph.Records)
        {
            _logger.LogDebug("Resolving inheritance for record {CkRecordId}", ckRecordKeyValue.Key);

            if (failedModelIds != null)
            {
                var recordGraph = GetAndUpdateRecordGraphSafe(handledRecordHashSet, modelGraph, ckRecordKeyValue.Key,
                    originFileResolver, operationResult, failedModelIds);
                if (recordGraph != null)
                {
                    GetDirectedRecordAttributes(modelGraph, recordGraph, originFileResolver, operationResult);
                }
            }
            else
            {
                var recordGraph = GetAndUpdateRecordGraph(handledRecordHashSet, modelGraph, ckRecordKeyValue.Key,
                    originFileResolver, operationResult);
                GetDirectedRecordAttributes(modelGraph, recordGraph, originFileResolver, operationResult);
            }
        }

        _logger.LogDebug("Resolving dependencies based on inheritance");
        BuildInheritedConfiguration(modelGraph, failedTypeIds, originFileResolver, operationResult);

        _logger.LogDebug("Resolving interfaces and methods");
        ResolveInterfacesAndMethods(modelGraph, failedTypeIds, originFileResolver, operationResult);

        _logger.LogDebug("Validating display rules");
        ValidateDisplayRules(modelGraph, failedTypeIds, originFileResolver, operationResult);

        _logger.LogDebug("Resolving inheritance completed");

        return modelGraph;
    }

    private static readonly HashSet<string> ReservedMethodNames =
        new(StringComparer.OrdinalIgnoreCase) { "Create", "Update", "Delete" };

    /// <summary>
    ///     CK v2 (AB#5667 / AB#5669): completes <see cref="CkTypeGraph.AllImplementedInterfaces" /> (own ∪ base) and
    ///     <see cref="CkTypeGraph.AllMethods" /> (base ∪ own) along the whole base-type chain, checks the interface
    ///     rules I-1..I-4 and the method rules M-1..M-5 at the declaring type, and fills
    ///     <see cref="CkInterfaceGraph.ImplementingTypes" />. Runs after attribute flattening, so members a type
    ///     inherits satisfy an interface.
    /// </summary>
    private static void ResolveInterfacesAndMethods(CkModelGraph modelGraph, HashSet<CkId<CkTypeId>> failedTypeIds,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        ResolveInterfaceHierarchy(modelGraph);
        ValidateInterfaces(modelGraph, originFileResolver, operationResult);

        foreach (var pair in modelGraph.Types)
        {
            var ckTypeId = pair.Key;
            var typeGraph = pair.Value;
            if (failedTypeIds.Contains(ckTypeId))
            {
                continue;
            }

            var location = originFileResolver.Resolve(ckTypeId);
            var baseGraphs = typeGraph.BaseTypes
                .Select(b => modelGraph.Types.TryGetValue(b.BaseCkTypeId, out var g) ? g : null)
                .Where(g => g != null)
                .Select(g => g!)
                .ToList();

            // Inheritance: nearest base first, so the nearest declaration of a method id wins.
            foreach (var baseGraph in baseGraphs)
            {
                typeGraph.InheritInterfaces(baseGraph.DeclaredImplements);
                typeGraph.InheritMethods(baseGraph.DefinedMethods.Select(m => new CkMethodGraph(baseGraph.CkTypeId, m)));
            }

            ValidateMethods(typeGraph, baseGraphs, ckTypeId, location, operationResult);

            // F1.1-S5: implementing an interface implements every interface it extends.
            typeGraph.InheritInterfaces(typeGraph.AllImplementedInterfaces
                .SelectMany(i => modelGraph.Interfaces.TryGetValue(i, out var g) ? g.AllExtendedInterfaces : [])
                .ToList());

            foreach (var ckInterfaceId in typeGraph.DeclaredImplements)
            {
                if (modelGraph.Interfaces.TryGetValue(ckInterfaceId, out var interfaceGraph))
                {
                    ValidateImplementation(typeGraph, interfaceGraph, ckTypeId, location, operationResult);
                    ValidateAssociationMembers(modelGraph, typeGraph, interfaceGraph, ckTypeId, location,
                        operationResult);
                }
            }

            InheritInterfaceMethods(modelGraph, typeGraph, baseGraphs, ckTypeId, location, operationResult);

            foreach (var ckInterfaceId in typeGraph.AllImplementedInterfaces)
            {
                if (modelGraph.Interfaces.TryGetValue(ckInterfaceId, out var interfaceGraph))
                {
                    interfaceGraph.AddImplementingType(ckTypeId);
                }
            }
        }
    }

    /// <summary>
    ///     CK v2 (F1.1-S5): computes <see cref="CkInterfaceGraph.AllExtendedInterfaces" /> (transitive, in
    ///     declaration order, depth first) and the inherited members of every interface. Unknown entries and cycles
    ///     are skipped here; the compiler rules report them (F1.2-S4).
    /// </summary>
    private static void ResolveInterfaceHierarchy(CkModelGraph modelGraph)
    {
        foreach (var interfaceGraph in modelGraph.Interfaces.Values)
        {
            var all = new List<CkId<CkInterfaceId>>();
            var visited = new HashSet<CkId<CkInterfaceId>> { interfaceGraph.CkInterfaceId };

            void Visit(IEnumerable<CkId<CkInterfaceId>> extends)
            {
                foreach (var extended in extends)
                {
                    if (!visited.Add(extended) || !modelGraph.Interfaces.TryGetValue(extended, out var extendedGraph))
                    {
                        continue;
                    }

                    all.Add(extended);
                    Visit(extendedGraph.DeclaredExtends);
                }
            }

            Visit(interfaceGraph.DeclaredExtends);
            interfaceGraph.SetInheritedMembers(all, all.Select(i => modelGraph.Interfaces[i]));
        }
    }

    /// <summary>
    ///     F1.2-S4 (AB#5913): <c>extends</c> cycles (118), conflicting members across the interface and its parents
    ///     (119: one name for two attributes, or one attribute under two names), and the method rules for interface
    ///     methods (M-1 duplicate id, M-2..M-5 as for types).
    /// </summary>
    private static void ValidateInterfaces(CkModelGraph modelGraph, IOriginFileResolver originFileResolver,
        OperationResult operationResult)
    {
        foreach (var interfaceGraph in modelGraph.Interfaces.Values)
        {
            var id = interfaceGraph.CkInterfaceId;
            var location = originFileResolver.Resolve(id);

            // Cycle: an interface reachable from its own extends.
            var reachable = new HashSet<CkId<CkInterfaceId>>();
            var stack = new Stack<CkId<CkInterfaceId>>(interfaceGraph.DeclaredExtends.Where(e => e != id));
            while (stack.Count > 0)
            {
                var next = stack.Pop();
                if (!reachable.Add(next) || !modelGraph.Interfaces.TryGetValue(next, out var nextGraph))
                {
                    continue;
                }

                foreach (var extended in nextGraph.DeclaredExtends)
                {
                    stack.Push(extended);
                }
            }

            if (reachable.Contains(id))
            {
                operationResult.AddMessage(MessageCodes.CkInterfaceExtendsInvalid(location, id,
                    string.Join(", ", interfaceGraph.DeclaredExtends), "the extends chain leads back to the interface (cycle)"));
            }

            // Member conflicts (own members win in AllAttributes, so compare the declared members of every level).
            var levels = new[] { interfaceGraph }
                .Concat(interfaceGraph.AllExtendedInterfaces.Select(e => modelGraph.Interfaces[e])).ToList();
            var members = levels.SelectMany(l => l.Attributes.Values.Select(a => (Interface: l.CkInterfaceId, Member: a)))
                .ToList();
            foreach (var group in members.GroupBy(m => m.Member.AttributeName, StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Select(m => m.Member.CkAttributeId).Distinct().Count() > 1))
            {
                operationResult.AddMessage(MessageCodes.CkInterfaceMemberConflict(location, id,
                    $"the name '{group.Key}' stands for " + string.Join(" and ",
                        group.Select(m => $"'{m.Member.CkAttributeId}' ({m.Interface})").Distinct())));
            }

            foreach (var group in members.GroupBy(m => m.Member.CkAttributeId)
                         .Where(g => g.Select(m => m.Member.AttributeName).Distinct(StringComparer.Ordinal).Count() > 1))
            {
                operationResult.AddMessage(MessageCodes.CkInterfaceMemberConflict(location, id,
                    $"attribute '{group.Key}' is a member under the names " + string.Join(" and ",
                        group.Select(m => $"'{m.Member.AttributeName}' ({m.Interface})").Distinct())));
            }

            foreach (var duplicate in interfaceGraph.DefinedMethods.GroupBy(m => m.MethodId).Where(g => g.Count() > 1))
            {
                operationResult.AddMessage(MessageCodes.CkMethodIdNotUnique(location, duplicate.Key, id,
                    "the method id is declared more than once on the interface"));
            }

            foreach (var method in interfaceGraph.DefinedMethods)
            {
                ValidateMethodDefinition(method, id, location, operationResult, isInterfaceMethod: true, isAbstractType: false);
            }
        }
    }

    /// <summary>
    ///     F1.2-S4: every required association member of an implemented interface (and its parents) is provided by
    ///     an outbound association of the type (own or inherited) with the same role, a compatible target and a
    ///     multiplicity at least as strict as the member's (121).
    /// </summary>
    private static void ValidateAssociationMembers(CkModelGraph modelGraph, CkTypeGraph typeGraph,
        CkInterfaceGraph interfaceGraph, CkId<CkTypeId> ckTypeId, string location, OperationResult operationResult)
    {
        var outbound = typeGraph.Associations.Out.Owned.Concat(typeGraph.Associations.Out.Inherited).ToList();
        foreach (var member in interfaceGraph.AllAssociations.Select(a => a.Definition).Where(m => !m.IsOptional))
        {
            if (!modelGraph.AssociationRoles.ContainsKey(member.CkRoleId))
            {
                continue; // 120
            }

            var satisfied = outbound.Any(a =>
                a.CkRoleId == member.CkRoleId &&
                IsCompatibleTarget(modelGraph, a, member) &&
                (member.Multiplicity == null || Permissiveness(a.Multiplicity) <= Permissiveness(member.Multiplicity.Value)));
            if (!satisfied)
            {
                var target = member.TargetCkTypeId != null
                    ? $"type '{member.TargetCkTypeId}'"
                    : $"an implementor of '{member.TargetCkInterfaceId}'";
                operationResult.AddMessage(MessageCodes.CkInterfaceAssociationMissing(location, ckTypeId,
                    interfaceGraph.CkInterfaceId, member.CkRoleId, target,
                    member.Multiplicity == null ? "" : $" with multiplicity {member.Multiplicity}"));
            }
        }
    }

    private static int Permissiveness(MultiplicitiesDto multiplicity) => multiplicity switch
    {
        MultiplicitiesDto.One => 0,
        MultiplicitiesDto.ZeroOrOne => 1,
        _ => 2
    };

    private static bool IsCompatibleTarget(CkModelGraph modelGraph, CkTypeAssociationGraph association,
        CkInterfaceAssociationDto member)
    {
        if (!modelGraph.Types.TryGetValue(association.TargetCkTypeId, out var targetType))
        {
            return false;
        }

        if (member.TargetCkTypeId != null)
        {
            return association.TargetCkTypeId == member.TargetCkTypeId ||
                   targetType.BaseTypes.Any(b => b.BaseCkTypeId == member.TargetCkTypeId);
        }

        var required = member.TargetCkInterfaceId!;
        if (association.TargetCkInterfaceId is { } narrowed &&
            (narrowed == required || modelGraph.Interfaces.TryGetValue(narrowed, out var narrowedGraph) &&
                narrowedGraph.AllExtendedInterfaces.Contains(required)))
        {
            return true;
        }

        return targetType.AllImplementedInterfaces.Contains(required);
    }

    /// <summary>
    ///     F1.2-S4: a type inherits the methods of the interfaces it implements (definitions only; the declaring
    ///     type is the highest type in the chain that implements the interface). Redeclaring an interface method id
    ///     with another signature is 122.
    /// </summary>
    private static void InheritInterfaceMethods(CkModelGraph modelGraph, CkTypeGraph typeGraph,
        IReadOnlyList<CkTypeGraph> baseGraphs, CkId<CkTypeId> ckTypeId, string location,
        OperationResult operationResult)
    {
        foreach (var interfaceId in typeGraph.AllImplementedInterfaces)
        {
            if (!modelGraph.Interfaces.TryGetValue(interfaceId, out var interfaceGraph))
            {
                continue;
            }

            foreach (var method in interfaceGraph.AllMethods.Values)
            {
                if (typeGraph.AllMethods.TryGetValue(method.Definition.MethodId, out var existing))
                {
                    // AB#6335 (gate finding H3): a redeclaration may not hide a public interface's method.
                    if (existing.DeclaringCkTypeId == ckTypeId &&
                        typeGraph.DefinedMethods.Contains(existing.Definition) &&
                        interfaceGraph.Visibility == CkVisibilityDto.Public &&
                        CkModifiers.ResolveVisibility(existing.Definition.Visibility) == CkVisibilityDto.Internal)
                    {
                        operationResult.AddMessage(MessageCodes.CkInconsistentVisibility(location, ckTypeId,
                            $"redeclares method '{method.Definition.MethodId}' of the public interface " +
                            $"'{method.DeclaringCkInterfaceId}' as internal — callers through the interface would " +
                            "lose it; make the redeclaration public"));
                    }

                    // AB#6336 (gate finding H2): only the invocation contract must match; descriptions,
                    // authorization and execution of the redeclaration may differ (the type's own apply).
                    if (existing.DeclaringCkTypeId == ckTypeId &&
                        typeGraph.DefinedMethods.Contains(existing.Definition) &&
                        SemVer.CkMethodContract.FirstDifference(method.Definition, existing.Definition) is { } difference)
                    {
                        operationResult.AddMessage(MessageCodes.CkInterfaceMethodConflict(location, ckTypeId,
                            method.Definition.MethodId, method.DeclaringCkInterfaceId, difference));
                    }

                    continue;
                }

                // The highest type of the chain that implements the interface declares the inherited method.
                var declaring = baseGraphs.AsEnumerable().Reverse()
                    .FirstOrDefault(b => b.AllImplementedInterfaces.Contains(interfaceId))?.CkTypeId ?? ckTypeId;
                typeGraph.InheritMethods([new CkMethodGraph(declaring, method.Definition)]);
            }
        }
    }

    /// <summary>
    ///     CK v2 (AB#5667) rules I-1..I-4 for one declared <c>implements</c> entry.
    /// </summary>
    private static void ValidateImplementation(CkTypeGraph typeGraph, CkInterfaceGraph interfaceGraph,
        CkId<CkTypeId> ckTypeId, string location, OperationResult operationResult)
    {
        var ckInterfaceId = interfaceGraph.CkInterfaceId;
        // The merged members (ReferenceResolver): unknown (94) and duplicate (127) members are already reported
        // there and must not produce follow-up implementation errors.
        // F1.1-S5: inherited members (extends) are part of the contract.
        foreach (var member in interfaceGraph.AllAttributes.Values)
        {
            if (!typeGraph.AllAttributes.TryGetValue(member.CkAttributeId, out var assignment))
            {
                // I-1
                if (!member.IsOptional)
                {
                    operationResult.AddMessage(MessageCodes.CkInterfaceMemberMissing(location, ckTypeId,
                        ckInterfaceId, member.CkAttributeId, member.AttributeName));
                }

                continue;
            }

            // I-2
            if (!member.IsOptional && assignment.IsOptional)
            {
                operationResult.AddMessage(MessageCodes.CkInterfaceMemberMultiplicityMismatch(location, ckTypeId,
                    ckInterfaceId, member.CkAttributeId, member.AttributeName));
            }

            // I-3
            if (!string.Equals(assignment.AttributeName, member.AttributeName, StringComparison.Ordinal))
            {
                operationResult.AddMessage(MessageCodes.CkInterfaceMemberNameMismatch(location, ckTypeId,
                    ckInterfaceId, member.CkAttributeId, assignment.AttributeName, member.AttributeName));
            }

            // I-4
            if (assignment.Access == CkAttributeAccessDto.Hidden)
            {
                operationResult.AddMessage(MessageCodes.CkInterfaceMemberHidden(location, ckTypeId, ckInterfaceId,
                    member.CkAttributeId, member.AttributeName));
            }
        }
    }

    /// <summary>
    ///     CK v2 (AB#5669) rules M-1..M-5 for the methods declared on a type.
    /// </summary>
    private static void ValidateMethods(CkTypeGraph typeGraph, IReadOnlyCollection<CkTypeGraph> baseGraphs,
        CkId<CkTypeId> ckTypeId, string location, OperationResult operationResult)
    {
        // M-1: unique per type, and no re-declaration (override) of an inherited method id.
        foreach (var duplicate in typeGraph.DefinedMethods.GroupBy(m => m.MethodId).Where(g => g.Count() > 1))
        {
            operationResult.AddMessage(MessageCodes.CkMethodIdNotUnique(location, duplicate.Key, ckTypeId,
                "the method id is declared more than once on the type"));
        }

        foreach (var method in typeGraph.DefinedMethods)
        {
            var declaringBase = baseGraphs.FirstOrDefault(b => b.DefinedMethods.Any(m => m.MethodId == method.MethodId));
            if (declaringBase != null)
            {
                operationResult.AddMessage(MessageCodes.CkMethodIdNotUnique(location, method.MethodId, ckTypeId,
                    $"it is inherited from '{declaringBase.CkTypeId}'; overriding an inherited method is not supported"));
            }

            ValidateMethodDefinition(method, ckTypeId, location, operationResult, isInterfaceMethod: false,
                isAbstractType: typeGraph.IsAbstract);
        }

        ValidateAtMostOneReplacesGenericCreate(typeGraph, ckTypeId, location, operationResult);
    }

    /// <summary>
    ///     Method rules M-2..M-5 for one definition — of a type or (F1.2-S4) of an interface.
    /// </summary>
    private static void ValidateMethodDefinition(CkMethodDto method, object ckTypeId, string location,
        OperationResult operationResult, bool isInterfaceMethod, bool isAbstractType)
    {
        {
            // M-2
            var methodName = GetMethodName(method.MethodId);
            if (ReservedMethodNames.Contains(methodName))
            {
                operationResult.AddMessage(MessageCodes.CkMethodNameReserved(location, method.MethodId, ckTypeId,
                    methodName));
            }

            // M-3
            foreach (var duplicate in (method.Parameters ?? []).GroupBy(p => p.Name).Where(g => g.Count() > 1))
            {
                operationResult.AddMessage(MessageCodes.CkMethodParameterInvalid(location, method.MethodId, ckTypeId,
                    $"parameter name '{duplicate.Key}' is not unique"));
            }

            foreach (var parameter in method.Parameters ?? [])
            {
                ValidateValueType($"parameter '{parameter.Name}'", parameter.ValueType, parameter.ValueCkRecordId,
                    parameter.ValueCkEnumId, method.MethodId, ckTypeId, location, operationResult);
            }

            if (method.Result != null)
            {
                ValidateValueType("the result", method.Result.ValueType, method.Result.ValueCkRecordId,
                    method.Result.ValueCkEnumId, method.MethodId, ckTypeId, location, operationResult);
            }

            // M-4
            foreach (var duplicate in (method.Errors ?? []).GroupBy(e => e.Code).Where(g => g.Count() > 1))
            {
                operationResult.AddMessage(MessageCodes.CkMethodErrorCodeInvalid(location, duplicate.Key,
                    method.MethodId, ckTypeId, "the code is declared more than once"));
            }

            foreach (var error in (method.Errors ?? []).Where(e =>
                         e.Code.StartsWith("METHOD_", StringComparison.Ordinal)))
            {
                operationResult.AddMessage(MessageCodes.CkMethodErrorCodeInvalid(location, error.Code,
                    method.MethodId, ckTypeId, "the prefix 'METHOD_' is reserved for platform errors"));
            }

            // M-5
            if (method.Kind == CkMethodKindDto.Static && method.Authorization?.AllowSelf == true)
            {
                operationResult.AddMessage(MessageCodes.CkMethodAuthorizationInvalid(location, method.MethodId,
                    ckTypeId, "'allowSelf: true' requires an instance method, a static method has no target entity"));
            }

            ValidateMethodHandler(method, ckTypeId, location, operationResult, isInterfaceMethod);
            ValidateMethodMode(method, ckTypeId, location, operationResult);
            ValidateMethodReplacesGenericCreate(method, ckTypeId, location, operationResult, isInterfaceMethod,
                isAbstractType);
            ValidateMethodDataAccess(method, ckTypeId, location, operationResult);
            ValidateMethodCallerKeys(method, ckTypeId, location, operationResult);

            // N4 (AB#6338): role and scope names are compared as sets by the classifier and the F3.4 gateway; a name
            // with separators or spaces could be mistaken for several names or an empty one.
            foreach (var (kind, names) in new[] { ("role", method.Authorization?.Roles), ("scope", method.Authorization?.Scopes) })
            {
                foreach (var name in names ?? [])
                {
                    if (!IsValidAuthorizationName(name))
                    {
                        operationResult.AddMessage(MessageCodes.CkMethodAuthorizationInvalid(location, method.MethodId,
                            ckTypeId,
                            $"{kind} name '{name}' is invalid — use letters, digits and '_', '-', '.', ':' or '/', " +
                            "starting with a letter or digit"));
                    }
                }
            }
        }
    }

    /// <summary>
    ///     M-9 (AB#6925, message 142): <c>execution.mode</c> is <c>sync</c> or <c>async</c> (exact, lower-case — the
    ///     schema has no <c>enum</c> so the message names the method). <c>async</c> requires a service handler: a pipeline
    ///     handler answers synchronously only (Phase 3), and asynchronous methods are limited to service handlers of bot
    ///     job types (decision OD-10). <c>async</c> together with <c>idempotent: true</c> is allowed: an idempotent
    ///     method skips the idempotency key store for async calls as for sync ones (AB#7896). The mode of an interface
    ///     method is part of the invocation contract, so a redeclaring type keeps it (rule 122).
    /// </summary>
    private static void ValidateMethodMode(CkMethodDto method, object ckTypeId, string location,
        OperationResult operationResult)
    {
        var mode = method.Execution?.Mode;
        if (mode == null)
        {
            return;
        }

        if (!CkMethodModes.IsKnown(mode))
        {
            operationResult.AddMessage(MessageCodes.CkMethodModeInvalid(location, method.MethodId, ckTypeId,
                $"unknown mode '{mode}' — use '{CkMethodModes.Sync}' or '{CkMethodModes.Async}' (lower-case)"));
            return;
        }

        if (mode == CkMethodModes.Async && method.Execution?.Handler == CkMethodHandlers.Pipeline)
        {
            operationResult.AddMessage(MessageCodes.CkMethodModeInvalid(location, method.MethodId, ckTypeId,
                $"'{CkMethodModes.Async}' is not allowed with 'handler: {CkMethodHandlers.Pipeline}' — a pipeline handler " +
                $"answers synchronously only; use 'handler: {CkMethodHandlers.Service}' for an asynchronous method"));
        }
    }

    /// <summary>
    ///     M-6 (AB#6877, message 131): <c>execution.handler</c> is <c>service</c> or <c>pipeline</c>. A pipeline method
    ///     declares an explicit <c>timeoutSeconds</c> (the pipeline run is bounded by it, the platform default is not
    ///     a safe choice for a long-running pipeline) and is declared on a type, never on an interface: the pipeline
    ///     binds by the well-known name equal to one qualified method id (<c>Model/Type.Method-1</c>), which an
    ///     interface method — implemented by many types — does not have. A type that implements the interface
    ///     redeclares the method with <c>handler: pipeline</c> itself (execution is not part of the invocation
    ///     contract, rule 122).
    ///     AB#7004 (message 132, OD-9 Option A): a pipeline method has no <c>sensitive</c> parameter. A pipeline
    ///     execution stores its input, so the compiler refuses the combination; the pipeline handler runtime refuses
    ///     such a method as well (defence in depth). A sensitive RESULT is not covered (no result-sensitivity flag).
    /// </summary>

    private static void ValidateMethodHandler(CkMethodDto method, object ckTypeId, string location,
        OperationResult operationResult, bool isInterfaceMethod)
    {
        var handler = method.Execution?.Handler;
        if (handler == null)
        {
            return;
        }

        if (!CkMethodHandlers.IsKnown(handler))
        {
            operationResult.AddMessage(MessageCodes.CkMethodHandlerInvalid(location, method.MethodId, ckTypeId,
                $"unknown handler '{handler}' — use '{CkMethodHandlers.Service}' or '{CkMethodHandlers.Pipeline}' (lower-case)"));
            return;
        }

        if (handler != CkMethodHandlers.Pipeline)
        {
            return;
        }

        if (method.Execution?.TimeoutSeconds == null)
        {
            operationResult.AddMessage(MessageCodes.CkMethodHandlerInvalid(location, method.MethodId, ckTypeId,
                "a pipeline method must declare an explicit 'timeoutSeconds' (1-300)"));
        }

        if (isInterfaceMethod)
        {
            operationResult.AddMessage(MessageCodes.CkMethodHandlerInvalid(location, method.MethodId, ckTypeId,
                "'pipeline' is not allowed on an interface method — the pipeline binds by the qualified method id of " +
                "one type; redeclare the method on the implementing type with 'handler: pipeline'"));
        }

        var sensitiveParameters = (method.Parameters ?? []).Where(p => p.Sensitive).Select(p => $"'{p.Name}'").ToList();
        if (sensitiveParameters.Count > 0)
        {
            operationResult.AddMessage(MessageCodes.CkMethodPipelineSensitiveParameter(location, method.MethodId,
                ckTypeId, string.Join(", ", sensitiveParameters)));
        }

        // AB#7006 (message 134): a pipeline execution stores its output, so a sensitive result cannot be hidden from
        // it. Reported next to 132 when both apply (the remedies differ: a parameter can be dropped, a result not).
        if (method.Result?.Sensitive == true)
        {
            operationResult.AddMessage(MessageCodes.CkMethodPipelineSensitiveResult(location, method.MethodId, ckTypeId));
        }
    }

    /// <summary>
    ///     AB#7036 (message 135): <c>authorization.dataAccess</c> must be <c>Read</c> or <c>Write</c> (a model from YAML
    ///     is stopped by the schema first; this covers a JSON or programmatic model with another value), and a method
    ///     that replaces the generic create cannot be <c>Read</c> — creating an entity is a write. The ckLanguage 2
    ///     requirement is message 90 (<c>ElementResolver</c>).
    /// </summary>
    private static void ValidateMethodDataAccess(CkMethodDto method, object ckTypeId, string location,
        OperationResult operationResult)
    {
        var dataAccess = method.Authorization?.DataAccess;
        if (dataAccess == null)
        {
            return;
        }

        string? reason = null;
        if (!Enum.IsDefined(typeof(CkMethodDataAccessDto), dataAccess.Value))
        {
            reason = $"the value '{(int)dataAccess.Value}' is unknown — use 'Read' or 'Write'";
        }
        else if (dataAccess == CkMethodDataAccessDto.Read && method.ReplacesGenericCreate)
        {
            reason = "'Read' is not allowed on a method that replaces the generic create — creating an entity is a " +
                     "write; omit the key or use 'Write'";
        }

        if (reason != null)
        {
            operationResult.AddMessage(MessageCodes.CkMethodDataAccessInvalid(location, method.MethodId, ckTypeId,
                reason));
        }
    }

    /// <summary>
    ///     Message 104: the two caller keys of <c>authorization</c> widen who may call a method, so their combination must
    ///     be unambiguous. <c>allowParentTenantAdministration</c> needs a non-empty <c>roles</c> list (a parent tenant's
    ///     caller is admitted only through a declared role, never through the administrator default) and no
    ///     <c>anyTenantCaller</c>; <c>anyTenantCaller</c> replaces the role check, so declaring roles next to it is refused
    ///     rather than silently ignored. The ckLanguage 2 requirement is message 90 (<c>ElementResolver</c>).
    /// </summary>
    private static void ValidateMethodCallerKeys(CkMethodDto method, object ckTypeId, string location,
        OperationResult operationResult)
    {
        var authorization = method.Authorization;
        if (authorization is null || (!authorization.AllowParentTenantAdministration && !authorization.AnyTenantCaller))
        {
            return;
        }

        var hasRoles = authorization.Roles?.Any(r => !string.IsNullOrWhiteSpace(r)) == true;
        string? reason = null;
        if (authorization.AllowParentTenantAdministration && authorization.AnyTenantCaller)
        {
            reason = "'allowParentTenantAdministration' and 'anyTenantCaller' exclude each other — a parent tenant's " +
                     "caller is admitted only through a declared role";
        }
        else if (authorization.AllowParentTenantAdministration && !hasRoles)
        {
            reason = "'allowParentTenantAdministration: true' requires a non-empty 'roles' list — a parent tenant's " +
                     "caller is admitted only through a declared role";
        }
        else if (authorization.AnyTenantCaller && hasRoles)
        {
            reason = "'anyTenantCaller: true' replaces the role check — remove 'roles' or the key";
        }

        if (reason != null)
        {
            operationResult.AddMessage(MessageCodes.CkMethodAuthorizationInvalid(location, method.MethodId, ckTypeId,
                reason));
        }
    }

    /// <summary>
    ///     M-7 (AB#7024, message 133): <c>replacesGenericCreate</c> makes a method the only way to create entities of
    ///     its type, so it needs a method that can run without a target entity — a <c>static</c> one — on a type that
    ///     can be created at all: not on an interface method (an interface has no entities of its own; the implementing
    ///     type declares the method) and not on an abstract type (it is never instantiated; derived concrete types
    ///     inherit nothing to replace). The ckLanguage 2 requirement is message 90 (<c>ElementResolver</c>).
    /// </summary>
    private static void ValidateMethodReplacesGenericCreate(CkMethodDto method, object ckTypeId, string location,
        OperationResult operationResult, bool isInterfaceMethod, bool isAbstractType)
    {
        if (!method.ReplacesGenericCreate)
        {
            return;
        }

        string? reason = null;
        string? explanation = null;
        if (isInterfaceMethod)
        {
            reason = ReplacesGenericCreateReasons.InterfaceMethod;
            explanation = "not allowed on an interface method — an interface has no entities of its own; declare the " +
                     "static method with the flag on the concrete type";
        }
        else if (method.Kind != CkMethodKindDto.Static)
        {
            reason = ReplacesGenericCreateReasons.InstanceMethod;
            explanation = "only a 'kind: Static' method can replace the generic create — an instance method needs an " +
                     "existing entity";
        }
        else if (isAbstractType)
        {
            reason = ReplacesGenericCreateReasons.AbstractType;
            explanation = "not allowed on an abstract type — it is never instantiated; declare the method on a concrete type";
        }

        if (reason != null && explanation != null)
        {
            operationResult.AddMessage(MessageCodes.CkMethodReplacesGenericCreateInvalid(location, method.MethodId,
                ckTypeId, reason, explanation));
        }
    }

    /// <summary>
    ///     M-7 (AB#7024, message 133): at most one method per concrete type — including the ones inherited from base
    ///     types — replaces the generic create, otherwise the creating method of the type would be ambiguous. Reported
    ///     on the type that declares one of the flagged methods, so a derived type is not reported again.
    /// </summary>
    private static void ValidateAtMostOneReplacesGenericCreate(CkTypeGraph typeGraph, CkId<CkTypeId> ckTypeId,
        string location, OperationResult operationResult)
    {
        if (typeGraph.IsAbstract || !typeGraph.DefinedMethods.Any(m => m.ReplacesGenericCreate))
        {
            return;
        }

        var flagged = typeGraph.AllMethods.Values.Where(m => m.ReplacesGenericCreate)
            .Select(m => m.QualifiedMethodId).OrderBy(id => id, StringComparer.Ordinal).ToList();
        if (flagged.Count <= 1)
        {
            return;
        }

        foreach (var method in typeGraph.DefinedMethods.Where(m => m.ReplacesGenericCreate))
        {
            operationResult.AddMessage(MessageCodes.CkMethodReplacesGenericCreateInvalid(location, method.MethodId,
                ckTypeId, ReplacesGenericCreateReasons.MultipleMethods, "at most one method per concrete type — including inherited ones — may replace the generic " +
                          $"create, but the type has {flagged.Count}: {string.Join(", ", flagged)}"));
        }
    }

    /// <summary>
    ///     The stable <c>reason</c> tokens of message 133 (<c>Parameters["reason"]</c>). They are a published contract
    ///     (see messageCodes.md): never rename or reuse one.
    /// </summary>
    internal static class ReplacesGenericCreateReasons
    {
        internal const string InstanceMethod = "instanceMethod";
        internal const string InterfaceMethod = "interfaceMethod";
        internal const string AbstractType = "abstractType";
        internal const string MultipleMethods = "multipleMethods";
    }

    private static bool IsValidAuthorizationName(string? name) =>
        name != null && name.Length > 0 &&
        name[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' &&
        name.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '.' or ':' or '/');

    private static void ValidateValueType(string what, AttributeValueTypesDto valueType, CkId<CkRecordId>? recordId,
        CkId<CkEnumId>? enumId, string methodId, object ckTypeId, string location,
        OperationResult operationResult)
    {
        string? reason = null;
        if (valueType == AttributeValueTypesDto.Record && recordId == null)
        {
            reason = $"{what} is of value type Record but declares no 'valueCkRecordId'";
        }
        else if (valueType != AttributeValueTypesDto.Record && recordId != null)
        {
            reason = $"{what} declares 'valueCkRecordId' but is of value type {valueType}";
        }
        else if (valueType == AttributeValueTypesDto.Enum && enumId == null)
        {
            reason = $"{what} is of value type Enum but declares no 'valueCkEnumId'";
        }
        else if (valueType != AttributeValueTypesDto.Enum && enumId != null)
        {
            reason = $"{what} declares 'valueCkEnumId' but is of value type {valueType}";
        }

        if (reason != null)
        {
            operationResult.AddMessage(MessageCodes.CkMethodParameterInvalid(location, methodId, ckTypeId, reason));
        }
    }

    /// <summary>
    ///     The method name without the element version: <c>ChangePassword-1</c> → <c>ChangePassword</c>.
    /// </summary>
    private static string GetMethodName(string methodId)
    {
        var index = methodId.LastIndexOf('-');
        return index > 0 ? methodId.Substring(0, index) : methodId;
    }

    /// <summary>
    /// Safe version of GetAndUpdateTypeGraph that does not throw on missing types.
    /// Instead, it records the failed model ID and returns null.
    /// </summary>
    private CkTypeGraph? GetAndUpdateTypeGraphSafe(HashSet<CkId<CkTypeId>> handledTypesHashSet,
        HashSet<CkId<CkTypeId>> failedTypeIds,
        CkModelGraph modelGraph, CkId<CkTypeId> ckTypeId,
        IOriginFileResolver originFileResolver, OperationResult operationResult, ISet<CkModelId> failedModelIds)
    {
        if (failedTypeIds.Contains(ckTypeId))
        {
            return null;
        }

        if (!modelGraph.Types.TryGetValue(ckTypeId, out var typeGraph))
        {
            operationResult.AddMessage(MessageCodes.CkTypeIdUnknown(originFileResolver.Resolve(ckTypeId), ckTypeId,
                UnknownCkElementHint.ForType(modelGraph, ckTypeId)));
            failedModelIds.Add(ckTypeId.ModelId);
            failedTypeIds.Add(ckTypeId);
            return null;
        }

        if (!handledTypesHashSet.Contains(ckTypeId))
        {
            var baseTypes = GetBaseTypesSafe(modelGraph, ckTypeId, originFileResolver, operationResult, failedModelIds,
                failedTypeIds);
            if (baseTypes == null)
            {
                return null;
            }

            typeGraph.AddBaseTypes(baseTypes);

            if (baseTypes.Any() && baseTypes.All(t =>
                    CompilerStatics.WhiteListedCkTypeIds.Any(v => v.IsSatisfiedBy(t.BaseCkTypeId))))
            {
                typeGraph.SetIsCollectionRoot(true);
                typeGraph.SetDefiningCollectionCkTypeId(typeGraph.CkTypeId);
            }

            ResolveDisplayRules(modelGraph, typeGraph, baseTypes);

            foreach (var ckTypeAttribute in typeGraph.DefinedAttributes)
            {
                if (!modelGraph.Attributes.TryGetValue(ckTypeAttribute.CkAttributeId, out var attributeGraph))
                {
                    operationResult.AddMessage(MessageCodes.CkAttributeIdNotFoundAtType(
                        originFileResolver.Resolve(ckTypeId),
                        ckTypeAttribute.CkAttributeId, ckTypeId));
                    continue;
                }

                typeGraph.TryAddAttribute(new CkTypeAttributeGraph(ckTypeAttribute.CkAttributeId, ckTypeAttribute,
                    attributeGraph));
            }

            handledTypesHashSet.Add(ckTypeId);
        }

        return typeGraph;
    }

    /// <summary>
    /// Validates the display rules declared on types: syntax (${path} interpolation with ?? coalesce)
    /// and that every referenced attribute path exists on the type (own attributes including record
    /// paths, no associations). Runs after attribute flattening so inherited attributes are visible.
    /// Errors are reported only at the declaring type — derived types inheriting the rule share the
    /// same attribute set (attribute merge is additive), so a rule valid at the declaring type is
    /// valid for all inheritors.
    /// </summary>
    private static void ValidateDisplayRules(CkModelGraph modelGraph, HashSet<CkId<CkTypeId>> failedTypeIds,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        foreach (var pair in modelGraph.Types)
        {
            var ckTypeId = pair.Key;
            var typeGraph = pair.Value;
            if (failedTypeIds.Contains(ckTypeId))
            {
                continue;
            }

            if (typeGraph.DisplayNameRuleDeclared)
            {
                ValidateDisplayRule(modelGraph, ckTypeId, typeGraph, typeGraph.DisplayNameRule!,
                    "displayNameRule", originFileResolver, operationResult);
            }

            if (typeGraph.DisplayDescriptionRuleDeclared)
            {
                ValidateDisplayRule(modelGraph, ckTypeId, typeGraph, typeGraph.DisplayDescriptionRule!,
                    "displayDescriptionRule", originFileResolver, operationResult);
            }

            if (typeGraph.OwnerAttributePathDeclared)
            {
                ValidateOwnerAttribute(modelGraph, ckTypeId, typeGraph, originFileResolver, operationResult);
            }

            ValidateRestrictedAttributeUse(modelGraph, ckTypeId, typeGraph, originFileResolver, operationResult);
        }
    }

    /// <summary>
    ///     Review M9 (CK v2): a Hidden attribute must not be reachable through derived or indirect fields —
    ///     a display rule feeds <c>rtDisplayName</c>/<c>rtDisplayDescription</c> (always readable and
    ///     filterable), a text index feeds full-text search, an owner path is compared against the caller.
    ///     Owner paths also reject MethodOnly (ownership must be settable by the generic path that creates the
    ///     entity). Message 105, reported at the declaring type.
    /// </summary>
    private static void ValidateRestrictedAttributeUse(CkModelGraph modelGraph, CkId<CkTypeId> ckTypeId,
        CkTypeGraph typeGraph, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var location = originFileResolver.Resolve(ckTypeId);

        void Check(string ruleProperty, string path, Func<CkAttributeAccessDto, bool> isRestricted)
        {
            var restricted = FindRestrictedSegment(modelGraph, typeGraph, path, isRestricted);
            if (restricted != null)
            {
                operationResult.AddMessage(MessageCodes.RestrictedAttributeInDerivedRule(location, ruleProperty,
                    path, ckTypeId, restricted.Value.Name, restricted.Value.Access));
            }
        }

        static bool IsHidden(CkAttributeAccessDto access) => access == CkAttributeAccessDto.Hidden;

        foreach (var (ruleProperty, rule, declared) in new[]
                 {
                     ("displayNameRule", typeGraph.DisplayNameRule, typeGraph.DisplayNameRuleDeclared),
                     ("displayDescriptionRule", typeGraph.DisplayDescriptionRule, typeGraph.DisplayDescriptionRuleDeclared)
                 })
        {
            if (!declared || string.IsNullOrWhiteSpace(rule))
            {
                continue;
            }

            var parseResult = DisplayRuleParser.Parse(rule!);
            if (!parseResult.IsValid)
            {
                continue; // reported by ValidateDisplayRule
            }

            foreach (var path in parseResult.ReferencedPaths)
            {
                Check(ruleProperty, path, IsHidden);
            }
        }

        if (typeGraph.OwnerAttributePathDeclared && !string.IsNullOrWhiteSpace(typeGraph.OwnerAttributePath))
        {
            Check("ownerAttributePath", typeGraph.OwnerAttributePath!,
                access => access is CkAttributeAccessDto.Hidden or CkAttributeAccessDto.MethodOnly);
        }

        // F1.2-S2 (review N5/N6): every index type, case-insensitive (Mongo resolves index paths that way), and in a
        // ckLanguage 2 model unknown paths are rejected instead of silently skipped.
        var rejectUnknownPaths = modelGraph.Models.TryGetValue(ckTypeId.ModelId, out var modelProperties) &&
                                 modelProperties.EffectiveCkLanguage >= 2;
        // Review G3 E-M1: all types of a collection share one document shape (attributes.<name>), and a collection
        // root carries the text indexes merged from its derived types — so an index path is checked against the type
        // itself AND every derived type: a sibling that assigns the attribute as Hidden would otherwise have its
        // values indexed (text search as a word oracle, unique index as an existence oracle).
        // Scopes for the Hidden check: the type, its derived types and every other type stored in the same collection
        // (the defining collection root and all its derived types — siblings included).
        CkTypeGraph? Lookup(CkId<CkTypeId> id) => modelGraph.Types.TryGetValue(id, out var graph) ? graph : null;
        var ownScopes = new List<CkTypeGraph> { typeGraph };
        ownScopes.AddRange(typeGraph.GetAllDerivedTypes(false).Select(Lookup).Where(d => d != null).Select(d => d!));
        var collectionRoot = typeGraph.DefiningCollectionRootCkTypeId is { } rootId ? Lookup(rootId) : null;
        var scopes = ownScopes.ToList();
        if (collectionRoot != null)
        {
            scopes.AddRange(new[] { collectionRoot }
                .Concat(collectionRoot.GetAllDerivedTypes(false).Select(Lookup).Where(d => d != null).Select(d => d!))
                .Where(c => !scopes.Contains(c)));
        }
        foreach (var index in typeGraph.Indexes)
        {
            foreach (var path in index.Fields.SelectMany(f => f.AttributePaths ?? []))
            {
                var walks = scopes.Select(scope => (Scope: scope, Walk: WalkAttributePath(modelGraph, scope, path, IsHidden)))
                    .ToList();
                var hidden = walks.FirstOrDefault(w => w.Walk.Restricted != null);
                if (hidden.Walk.Restricted is { } restricted)
                {
                    var name = hidden.Scope == typeGraph
                        ? restricted.Name
                        : $"{restricted.Name}' (assigned by '{hidden.Scope.CkTypeId}')";
                    operationResult.AddMessage(index.IndexType == IndexTypeDto.Text
                        ? MessageCodes.RestrictedAttributeInDerivedRule(location, "text index", path, ckTypeId,
                            name, restricted.Access)
                        : MessageCodes.HiddenAttributeIndexed(location, index.IndexType, ckTypeId, name, path));
                }
                else if (walks[0].Walk.UnknownSegment is { } unknown && rejectUnknownPaths && !IsSystemIndexPath(path) &&
                         // A collection root also carries the text/ascending indexes merged from its derived types
                         // (CkTypeGraph.MergeTextIndexes); such a path is valid when a derived type resolves it.
                         walks.Where(w => ownScopes.Contains(w.Scope)).Skip(1).All(w => w.Walk.UnknownSegment != null))
                {
                    operationResult.AddMessage(MessageCodes.UnknownIndexAttributePath(location, index.IndexType,
                        ckTypeId, path, unknown));
                }
            }
        }
    }

    /// <summary>
    ///     Index paths on entity system fields (<c>RtWellKnownName</c>, <c>RtBlueprintSource</c>, <c>CkTypeId</c>, ...)
    ///     are not attributes. <c>_id</c> is the database primary key (the stored form of <c>RtId</c>); the
    ///     <c>System/Entity</c> index <c>(CkTypeId, _id)</c> uses it, so a <c>ckLanguage: 2</c> System must be allowed to keep it.
    /// </summary>
    private static bool IsSystemIndexPath(string path) =>
        path.StartsWith("Rt", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("CkTypeId", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "_id", StringComparison.Ordinal);

    /// <summary>
    ///     Walks an attribute path (record segments allowed) and returns the first segment whose access is
    ///     restricted, or <c>null</c>. Unknown paths return <c>null</c> (reported elsewhere).
    /// </summary>
    private static (string Name, CkAttributeAccessDto Access)? FindRestrictedSegment(CkModelGraph modelGraph,
        CkTypeWithAttributesGraph scope, string path, Func<CkAttributeAccessDto, bool> isRestricted) =>
        WalkAttributePath(modelGraph, scope, path, isRestricted).Restricted;

    /// <summary>
    ///     Walks an attribute path (record segments allowed). Segments are matched case-insensitively (review N6:
    ///     Mongo resolves attribute paths with <c>OrdinalIgnoreCase</c>, so <c>passwordHash</c> reaches
    ///     <c>PasswordHash</c>). Returns the first restricted segment, or the first segment that names no attribute.
    /// </summary>
    private static ((string Name, CkAttributeAccessDto Access)? Restricted, string? UnknownSegment) WalkAttributePath(
        CkModelGraph modelGraph, CkTypeWithAttributesGraph scope, string path,
        Func<CkAttributeAccessDto, bool> isRestricted)
    {
        var current = scope;
        var segments = path.Split('.');
        for (var i = 0; i < segments.Length; i++)
        {
            if (!current.AllAttributesByName.TryGetValue(segments[i], out var attribute))
            {
                attribute = current.AllAttributesByName
                    .FirstOrDefault(a => string.Equals(a.Key, segments[i], StringComparison.OrdinalIgnoreCase)).Value;
                if (attribute == null)
                {
                    return (null, segments[i]);
                }
            }

            if (isRestricted(attribute.Access))
            {
                return ((attribute.AttributeName, attribute.Access), null);
            }

            if (i == segments.Length - 1)
            {
                return (null, null);
            }

            if (attribute.ValueCkRecordId == null ||
                !modelGraph.Records.TryGetValue(attribute.ValueCkRecordId, out var recordGraph))
            {
                // A further segment below a non-record attribute names nothing.
                return (null, segments[i + 1]);
            }

            current = recordGraph;
        }

        return (null, null);
    }

    /// <summary>
    /// Validates the owner attribute path declared on a type (AB#4978): dot-separated segments
    /// traverse single-valued Record attributes (RecordArray segments are rejected); the terminal
    /// segment must be of value type String (one owner) or StringArray (an owner set) — the
    /// owned-only data-permission predicate matches when the caller's subject id is the value or an
    /// element of it. A StringArray terminal raises the model's minEngineVersion
    /// (<c>CkEngineVersion.MultiValuedOwnerMinEngineVersion</c>).
    /// Runs after attribute flattening so inherited attributes are visible; like display rules,
    /// errors are reported only at the declaring type. Associations are not traversable.
    /// </summary>
    private static void ValidateOwnerAttribute(CkModelGraph modelGraph, CkId<CkTypeId> ckTypeId,
        CkTypeGraph typeGraph, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var location = originFileResolver.Resolve(ckTypeId);
        var ownerAttributePath = typeGraph.OwnerAttributePath!;

        var segments = ownerAttributePath.Split('.');
        CkTypeWithAttributesGraph scope = typeGraph;
        for (var i = 0; i < segments.Length; i++)
        {
            if (!scope.AllAttributesByName.TryGetValue(segments[i], out var attribute))
            {
                operationResult.AddMessage(MessageCodes.OwnerAttributeInvalid(location, ckTypeId,
                    ownerAttributePath,
                    $"segment '{segments[i]}' does not exist (associations are not supported)"));
                return;
            }

            if (i == segments.Length - 1)
            {
                if (attribute.ValueType == AttributeValueTypesDto.Secret)
                {
                    // AB#5528: a Secret attribute is stored encrypted and never compared or
                    // projected, so it can never identify the owner of an entity.
                    operationResult.AddMessage(MessageCodes.OwnerAttributeInvalid(location, ckTypeId,
                        ownerAttributePath,
                        "the terminal attribute is a Secret attribute - secrets cannot be owner attributes"));
                }
                else if (attribute.ValueType is not (AttributeValueTypesDto.String or AttributeValueTypesDto.StringArray))
                {
                    operationResult.AddMessage(MessageCodes.OwnerAttributeInvalid(location, ckTypeId,
                        ownerAttributePath,
                        $"the terminal attribute must be of value type String or StringArray, but is {attribute.ValueType}"));
                }

                return;
            }

            if (attribute.ValueType == AttributeValueTypesDto.RecordArray)
            {
                operationResult.AddMessage(MessageCodes.OwnerAttributeInvalid(location, ckTypeId,
                    ownerAttributePath,
                    $"segment '{segments[i]}' is a RecordArray — multi-valued ownership is not supported"));
                return;
            }

            if (attribute.ValueType != AttributeValueTypesDto.Record || attribute.ValueCkRecordId == null ||
                !modelGraph.Records.TryGetValue(attribute.ValueCkRecordId, out var recordGraph))
            {
                operationResult.AddMessage(MessageCodes.OwnerAttributeInvalid(location, ckTypeId,
                    ownerAttributePath,
                    $"segment '{segments[i]}' is not a Record attribute and cannot be traversed"));
                return;
            }

            scope = recordGraph;
        }
    }

    private static void ValidateDisplayRule(CkModelGraph modelGraph, CkId<CkTypeId> ckTypeId, CkTypeGraph typeGraph,
        string rule, string ruleProperty, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var location = originFileResolver.Resolve(ckTypeId);

        var parseResult = DisplayRuleParser.Parse(rule);
        if (!parseResult.IsValid)
        {
            foreach (var error in parseResult.Errors)
            {
                operationResult.AddMessage(MessageCodes.DisplayRuleSyntaxInvalid(location, ruleProperty, ckTypeId,
                    error));
            }

            return;
        }

        foreach (var attributePath in parseResult.ReferencedPaths)
        {
            if (!IsValidAttributePath(modelGraph, typeGraph, attributePath))
            {
                operationResult.AddMessage(MessageCodes.DisplayRuleAttributePathUnknown(location, ruleProperty,
                    ckTypeId, attributePath));
            }
        }
    }

    /// <summary>
    /// Checks an attribute path against a type's flattened attributes; dot-separated segments
    /// traverse record attributes (arbitrarily nested).
    /// </summary>
    private static bool IsValidAttributePath(CkModelGraph modelGraph, CkTypeWithAttributesGraph scope, string path)
    {
        var segments = path.Split('.');
        var current = scope;
        for (var i = 0; i < segments.Length; i++)
        {
            if (!current.AllAttributesByName.TryGetValue(segments[i], out var attribute))
            {
                return false;
            }

            if (i == segments.Length - 1)
            {
                return true;
            }

            if (attribute.ValueCkRecordId == null ||
                !modelGraph.Records.TryGetValue(attribute.ValueCkRecordId, out var recordGraph))
            {
                return false;
            }

            current = recordGraph;
        }

        return false;
    }

    /// <summary>
    /// Fills empty display rules from the base-type chain. The chain is ordered nearest-first, so the
    /// nearest declared (or already-inherited) rule wins; a rule declared on the type itself is never
    /// overwritten.
    /// </summary>
    private static void ResolveDisplayRules(CkModelGraph modelGraph, CkTypeGraph typeGraph,
        IEnumerable<CkGraphTypeInheritance> baseTypes)
    {
        foreach (var baseType in baseTypes)
        {
            if (!modelGraph.Types.TryGetValue(baseType.BaseCkTypeId, out var baseGraph))
            {
                continue;
            }

            typeGraph.InheritDisplayRules(baseGraph.DisplayNameRule, baseGraph.DisplayDescriptionRule);
            typeGraph.InheritOwnerAttribute(baseGraph.OwnerAttributePath);
        }
    }

    /// <summary>
    /// Fills an undeclared record key from the base-record chain (AB#5528, concept §4.6). The chain
    /// is ordered nearest-first, so the nearest declaring base wins; a key declared on the record
    /// itself is never overwritten.
    /// </summary>
    private static void InheritRecordKey(CkModelGraph modelGraph, CkRecordGraph recordGraph,
        IEnumerable<CkGraphRecordInheritance> baseRecords)
    {
        foreach (var baseRecord in baseRecords)
        {
            if (modelGraph.Records.TryGetValue(baseRecord.BaseCkRecordId, out var baseGraph))
            {
                recordGraph.InheritRecordKey(baseGraph.RecordKey);
            }
        }
    }

    /// <summary>
    /// Safe version of GetBaseTypes that does not throw on broken inheritance chains.
    /// Returns null if the type's model should be marked as failed.
    /// </summary>
    private static IList<CkGraphTypeInheritance>? GetBaseTypesSafe(CkModelGraph modelGraph,
        CkId<CkTypeId> ckTypeId, IOriginFileResolver originFileResolver, OperationResult operationResult,
        ISet<CkModelId> failedModelIds, HashSet<CkId<CkTypeId>> failedTypeIds)
    {
        var ckTypeIds = new List<CkGraphTypeInheritance>();

        var i = 0;
        CkId<CkTypeId>? currentCkTypeId = ckTypeId;
        CkId<CkTypeId> lastCkTypeId = ckTypeId;
        while (currentCkTypeId != null &&
               modelGraph.Types.TryGetValue(currentCkTypeId, out var currentCkType))
        {
            var baseCkTypeId = currentCkType.DerivedFromCkTypeId;

            if (i != 0)
            {
                if (currentCkType.IsFinal)
                {
                    operationResult.AddMessage(MessageCodes.DerivedFromCkTypeIdThatIsFinal(
                        originFileResolver.Resolve(ckTypeId),
                        currentCkTypeId, lastCkTypeId));
                    failedModelIds.Add(ckTypeId.ModelId);
                    failedTypeIds.Add(ckTypeId);
                    return null;
                }
            }

            if (baseCkTypeId != null)
            {
                ckTypeIds.Add(new CkGraphTypeInheritance(currentCkTypeId, baseCkTypeId, i++));
            }

            lastCkTypeId = currentCkTypeId;
            currentCkTypeId = baseCkTypeId;
        }

        if (currentCkTypeId != null)
        {
            operationResult.AddMessage(
                MessageCodes.UnknownCkTypeIdForInheritance(originFileResolver.Resolve(ckTypeId), currentCkTypeId));
            failedModelIds.Add(ckTypeId.ModelId);
            failedTypeIds.Add(ckTypeId);
            return null;
        }

        if (!ckTypeIds.Any())
        {
            if (!CompilerStatics.WhiteListedCkTypeIds.Any(x => x.ModelId.Name == ckTypeId.ModelId.Name
                                                               && x.Key.Name == ckTypeId.ElementId.Name))
            {
                operationResult.AddMessage(
                    MessageCodes.InheritanceMissing(originFileResolver.Resolve(ckTypeId), ckTypeId.ElementId.Name));
                failedModelIds.Add(ckTypeId.ModelId);
                failedTypeIds.Add(ckTypeId);
                return null;
            }
        }

        return ckTypeIds;
    }

    /// <summary>
    /// Safe version of GetAndUpdateRecordGraph that does not throw on missing records.
    /// </summary>
    private CkRecordGraph? GetAndUpdateRecordGraphSafe(HashSet<CkId<CkRecordId>> handledRecordHashSet,
        CkModelGraph modelGraph, CkId<CkRecordId> ckRecordId,
        IOriginFileResolver originFileResolver, OperationResult operationResult, ISet<CkModelId> failedModelIds)
    {
        if (!modelGraph.Records.TryGetValue(ckRecordId, out var recordGraph))
        {
            operationResult.AddMessage(MessageCodes.CkRecordIdUnknown(originFileResolver.Resolve(ckRecordId),
                ckRecordId, UnknownCkElementHint.ForRecord(modelGraph, ckRecordId)));
            failedModelIds.Add(ckRecordId.ModelId);
            return null;
        }

        if (!handledRecordHashSet.Contains(ckRecordId))
        {
            var baseTypes = GetBaseRecordsSafe(modelGraph, ckRecordId, originFileResolver, operationResult,
                failedModelIds);
            if (baseTypes == null)
            {
                return null;
            }

            recordGraph.AddBaseRecords(baseTypes);
            InheritRecordKey(modelGraph, recordGraph, baseTypes);

            foreach (var ckTypeAttribute in recordGraph.DefinedAttributes)
            {
                if (!modelGraph.Attributes.TryGetValue(ckTypeAttribute.CkAttributeId, out var attributeGraph))
                {
                    operationResult.AddMessage(MessageCodes.CkAttributeIdNotFoundAtRecord(
                        originFileResolver.Resolve(ckRecordId),
                        ckTypeAttribute.CkAttributeId, ckRecordId));
                    continue;
                }

                recordGraph.TryAddAttribute(new CkTypeAttributeGraph(ckTypeAttribute.CkAttributeId, ckTypeAttribute,
                    attributeGraph));
            }

            handledRecordHashSet.Add(ckRecordId);
        }

        return recordGraph;
    }

    /// <summary>
    /// Safe version of GetBaseRecords that does not throw on broken record inheritance chains.
    /// </summary>
    private static IList<CkGraphRecordInheritance>? GetBaseRecordsSafe(CkModelGraph modelGraph,
        CkId<CkRecordId> ckRecordId, IOriginFileResolver originFileResolver, OperationResult operationResult,
        ISet<CkModelId> failedModelIds)
    {
        var ckRecordIds = new List<CkGraphRecordInheritance>();

        var i = 0;
        CkId<CkRecordId>? currentCkRecordId = ckRecordId;
        CkId<CkRecordId> lastCkRecordId = ckRecordId;
        while (currentCkRecordId != null &&
               modelGraph.Records.TryGetValue(currentCkRecordId, out var currentCkType))
        {
            var baseCkRecordId = currentCkType.DerivedFromCkRecordId;

            if (i != 0)
            {
                if (currentCkType.IsFinal)
                {
                    operationResult.AddMessage(
                        MessageCodes.DerivedFromCkRecordIdThatIsFinal(originFileResolver.Resolve(ckRecordId),
                            currentCkRecordId, lastCkRecordId));
                    failedModelIds.Add(ckRecordId.ModelId);
                    return null;
                }
            }

            if (baseCkRecordId != null)
            {
                ckRecordIds.Add(new CkGraphRecordInheritance(currentCkRecordId, baseCkRecordId, i++));
            }

            lastCkRecordId = currentCkRecordId;
            currentCkRecordId = baseCkRecordId;
        }

        if (currentCkRecordId != null)
        {
            operationResult.AddMessage(
                MessageCodes.UnknownCkRecordIdForInheritance(originFileResolver.Resolve(ckRecordId),
                    currentCkRecordId));
            failedModelIds.Add(ckRecordId.ModelId);
            return null;
        }

        return ckRecordIds;
    }

    /// <summary>
    /// Safe version of GetDirectedAggregationsAndAttributes that skips types with failed resolution.
    /// </summary>
    private void GetDirectedAggregationsAndAttributesSafe(HashSet<CkId<CkTypeId>> handledTypesHashSet,
        HashSet<CkId<CkTypeId>> failedTypeIds,
        CkModelGraph ckModelGraph, CkTypeGraph originTypeGraph,
        IOriginFileResolver originFileResolver, OperationResult operationResult, ISet<CkModelId> failedModelIds)
    {
        _logger.LogDebug("Resolving directed aggregations and attributes for type {CkTypeId}",
            originTypeGraph.CkTypeId);
        for (var i = originTypeGraph.BaseTypes.Count - 1; i >= 0; i--)
        {
            var ckGraphTypeInheritance = originTypeGraph.BaseTypes.ElementAt(i);
            if (!ckModelGraph.Types.TryGetValue(ckGraphTypeInheritance.BaseCkTypeId, out var baseCkType))
            {
                continue;
            }

            foreach (var typeAttribute in baseCkType.DefinedAttributes)
            {
                if (!baseCkType.AllAttributes.TryGetValue(typeAttribute.CkAttributeId, out var ckTypeAttributeGraph))
                {
                    operationResult.AddMessage(MessageCodes.CkAttributeIdNotFoundAtType(
                        originFileResolver.Resolve(baseCkType.CkTypeId),
                        typeAttribute.CkAttributeId, baseCkType.CkTypeId));
                    continue;
                }

                if (!originTypeGraph.TryAddAttribute(ckTypeAttributeGraph))
                {
                    operationResult.AddMessage(
                        MessageCodes.CkTypeIdAttributeIdNotUniqueByInheritance(
                            originFileResolver.Resolve(originTypeGraph.CkTypeId),
                            baseCkType.CkTypeId, typeAttribute.CkAttributeId,
                            originTypeGraph.CkTypeId));
                }
            }
        }

        foreach (var typeAssociation in originTypeGraph.Associations.DefinedAssociations)
        {
            if (!ckModelGraph.AssociationRoles.TryGetValue(typeAssociation.CkRoleId, out var ckAssociationRole))
            {
                operationResult.AddMessage(MessageCodes.CkTypeIdAssociationRoleIdUnknown(
                    originFileResolver.Resolve(originTypeGraph.CkTypeId),
                    originTypeGraph.CkTypeId, typeAssociation.CkRoleId));
                continue;
            }

            var targetCkTypeGraph =
                GetAndUpdateTargetCkTypeGraphSafe(handledTypesHashSet, failedTypeIds, ckModelGraph, originTypeGraph,
                    typeAssociation, originFileResolver, operationResult, failedModelIds);
            if (targetCkTypeGraph == null)
            {
                continue;
            }

            if (originTypeGraph.Associations.Out.Owned.Any(x =>
                    x.CkRoleId == typeAssociation.CkRoleId && x.TargetCkTypeId == typeAssociation.TargetCkTypeId))
            {
                operationResult.AddMessage(MessageCodes.CkTypeIdAssociationNotUnique(
                    originFileResolver.Resolve(originTypeGraph.CkTypeId),
                    originTypeGraph.CkTypeId, typeAssociation.CkRoleId, typeAssociation.TargetCkTypeId));
                continue;
            }

            var duplicateTypeAssociations = originTypeGraph.BaseTypes.SelectMany(inh =>
            {
                if (!ckModelGraph.Types.TryGetValue(inh.BaseCkTypeId, out var baseCkTypeGraph))
                {
                    return [];
                }

                return baseCkTypeGraph.Associations.Out.Owned.Where(x =>
                        x.CkRoleId == typeAssociation.CkRoleId && originTypeGraph.BaseTypes.Any(y =>
                            y.BaseCkTypeId == x.TargetCkTypeId))
                    .Select(s => new { BaseCkTypeGraph = baseCkTypeGraph, s.TargetCkTypeId });
            }).ToList();

            if (duplicateTypeAssociations.Any())
            {
                foreach (var duplicateTypeAssociation in duplicateTypeAssociations)
                {
                    operationResult.AddMessage(MessageCodes.CkTypeIdMultipleOutgoingAssociationRepresentingSameRole(
                        originFileResolver.Resolve(originTypeGraph.CkTypeId),
                        originTypeGraph.CkTypeId,
                        typeAssociation.CkRoleId, typeAssociation.TargetCkTypeId,
                        duplicateTypeAssociation.BaseCkTypeGraph.CkTypeId, duplicateTypeAssociation.TargetCkTypeId));
                }

                continue;
            }

            if (typeAssociation.TargetCkAttributeIds != null)
            {
                var invalidCkAttributeIds = typeAssociation.TargetCkAttributeIds.Where(a =>
                    targetCkTypeGraph.AllAttributes.All(b => b.Key != a)).ToList();

                invalidCkAttributeIds.ForEach(a =>
                {
                    operationResult.AddMessage(MessageCodes.CkTypeIdUnknownTargetAttributeIdForAssociation(
                        originFileResolver.Resolve(originTypeGraph.CkTypeId), originTypeGraph.CkTypeId,
                        typeAssociation.CkRoleId, a, typeAssociation.TargetCkTypeId));
                });

                if (invalidCkAttributeIds.Any())
                {
                    continue;
                }
            }

            var inboundAssociationGraph = new CkTypeAssociationGraph(ckAssociationRole.InboundName,
                ckAssociationRole.InboundMultiplicity, originTypeGraph.CkTypeId, typeAssociation);
            var outboundAssociationGraph = new CkTypeAssociationGraph(ckAssociationRole.OutboundName,
                ckAssociationRole.OutboundMultiplicity, originTypeGraph.CkTypeId, typeAssociation);
            targetCkTypeGraph.Associations.In.Owned.Add(inboundAssociationGraph);
            originTypeGraph.Associations.Out.Owned.Add(outboundAssociationGraph);
        }

        var duplicateAttributeNames = originTypeGraph.AllAttributes.Values.GroupBy(a => a.AttributeName)
            .Where(a => a.Count() > 1).ToList();
        if (duplicateAttributeNames.Count > 0)
        {
            operationResult.AddMessage(
                MessageCodes.CkTypeIdAttributeNameNotUniqueByInheritance(
                    originFileResolver.Resolve(originTypeGraph.CkTypeId),
                    originTypeGraph.CkTypeId,
                    string.Join(", ", duplicateAttributeNames.Select(a => a.Key))));
        }
    }

    /// <summary>
    /// Safe version of GetAndUpdateTargetCkTypeGraph that returns null instead of throwing.
    /// </summary>
    private CkTypeGraph? GetAndUpdateTargetCkTypeGraphSafe(HashSet<CkId<CkTypeId>> handledTypesHashSet,
        HashSet<CkId<CkTypeId>> failedTypeIds,
        CkModelGraph ckModelGraph, CkTypeGraph typeGraph,
        CkTypeAssociationDto typeAssociation, IOriginFileResolver originFileResolver,
        OperationResult operationResult, ISet<CkModelId> failedModelIds)
    {
        if (!ckModelGraph.Types.ContainsKey(typeAssociation.TargetCkTypeId))
        {
            operationResult.AddMessage(MessageCodes.CkTypeIdUnknownTargetCkTypeIdForAssociation(
                originFileResolver.Resolve(typeGraph.CkTypeId),
                typeGraph.CkTypeId, typeAssociation.TargetCkTypeId, typeAssociation.CkRoleId,
                UnknownCkElementHint.ForType(ckModelGraph, typeAssociation.TargetCkTypeId)));
            failedModelIds.Add(typeGraph.CkTypeId.ModelId);
            failedTypeIds.Add(typeGraph.CkTypeId);
            return null;
        }

        return GetAndUpdateTypeGraphSafe(handledTypesHashSet, failedTypeIds, ckModelGraph,
            typeAssociation.TargetCkTypeId, originFileResolver, operationResult, failedModelIds);
    }

    private CkTypeGraph GetAndUpdateTypeGraph(HashSet<CkId<CkTypeId>> handledTypesHashSet, CkModelGraph modelGraph,
        CkId<CkTypeId> ckTypeId,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        if (!modelGraph.Types.TryGetValue(ckTypeId, out var typeGraph))
        {
            operationResult.AddMessage(MessageCodes.CkTypeIdUnknown(originFileResolver.Resolve(ckTypeId), ckTypeId,
                UnknownCkElementHint.ForType(modelGraph, ckTypeId)));
            throw ModelValidationException.UnknownCkTypeId(ckTypeId, UnknownCkElementHint.ForType(modelGraph, ckTypeId));
        }


        if (!handledTypesHashSet.Contains(ckTypeId))
        {
            var baseTypes = GetBaseTypes(modelGraph, ckTypeId, originFileResolver, operationResult);
            typeGraph.AddBaseTypes(baseTypes);

            if (baseTypes.Any() && baseTypes.All(t =>
                    CompilerStatics.WhiteListedCkTypeIds.Any(v => v.IsSatisfiedBy(t.BaseCkTypeId))))
            {
                typeGraph.SetIsCollectionRoot(true);
                typeGraph.SetDefiningCollectionCkTypeId(typeGraph.CkTypeId);
            }

            ResolveDisplayRules(modelGraph, typeGraph, baseTypes);

            foreach (var ckTypeAttribute in typeGraph.DefinedAttributes)
            {
                if (!modelGraph.Attributes.TryGetValue(ckTypeAttribute.CkAttributeId, out var attributeGraph))
                {
                    operationResult.AddMessage(MessageCodes.CkAttributeIdNotFoundAtType(
                        originFileResolver.Resolve(ckTypeId),
                        ckTypeAttribute.CkAttributeId, ckTypeId));
                    continue;
                }

                typeGraph.TryAddAttribute(new CkTypeAttributeGraph(ckTypeAttribute.CkAttributeId, ckTypeAttribute,
                    attributeGraph));
            }

            handledTypesHashSet.Add(ckTypeId);
        }

        return typeGraph;
    }

    private CkRecordGraph GetAndUpdateRecordGraph(HashSet<CkId<CkRecordId>> handledRecordHashSet,
        CkModelGraph modelGraph,
        CkId<CkRecordId> ckRecordId, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        if (!modelGraph.Records.TryGetValue(ckRecordId, out var recordGraph))
        {
            operationResult.AddMessage(MessageCodes.CkRecordIdUnknown(originFileResolver.Resolve(ckRecordId),
                ckRecordId, UnknownCkElementHint.ForRecord(modelGraph, ckRecordId)));
            throw ModelValidationException.UnknownCkRecordId(ckRecordId, UnknownCkElementHint.ForRecord(modelGraph, ckRecordId));
        }

        if (!handledRecordHashSet.Contains(ckRecordId))
        {
            var baseTypes = GetBaseRecords(modelGraph, ckRecordId, originFileResolver, operationResult);
            recordGraph.AddBaseRecords(baseTypes);
            InheritRecordKey(modelGraph, recordGraph, baseTypes);

            foreach (var ckTypeAttribute in recordGraph.DefinedAttributes)
            {
                if (!modelGraph.Attributes.TryGetValue(ckTypeAttribute.CkAttributeId, out var attributeGraph))
                {
                    operationResult.AddMessage(MessageCodes.CkAttributeIdNotFoundAtRecord(
                        originFileResolver.Resolve(ckRecordId),
                        ckTypeAttribute.CkAttributeId, ckRecordId));
                    continue;
                }

                recordGraph.TryAddAttribute(new CkTypeAttributeGraph(ckTypeAttribute.CkAttributeId, ckTypeAttribute,
                    attributeGraph));
            }

            handledRecordHashSet.Add(ckRecordId);
        }

        return recordGraph;
    }

    private void GetDirectedAggregationsAndAttributes(HashSet<CkId<CkTypeId>> handledTypesHashSet,
        CkModelGraph ckModelGraph,
        CkTypeGraph originTypeGraph, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        _logger.LogDebug("Resolving directed aggregations and attributes for type {CkTypeId}",
            originTypeGraph.CkTypeId);
        for (var i = originTypeGraph.BaseTypes.Count - 1; i >= 0; i--)
        {
            var ckGraphTypeInheritance = originTypeGraph.BaseTypes.ElementAt(i);
            var baseCkType = ckModelGraph.Types[ckGraphTypeInheritance.BaseCkTypeId];


            foreach (var typeAttribute in baseCkType.DefinedAttributes)
            {
                if (!baseCkType.AllAttributes.TryGetValue(typeAttribute.CkAttributeId, out var ckTypeAttributeGraph))
                {
                    operationResult.AddMessage(MessageCodes.CkAttributeIdNotFoundAtType(
                        originFileResolver.Resolve(baseCkType.CkTypeId),
                        typeAttribute.CkAttributeId, baseCkType.CkTypeId));
                    continue;
                }

                // Here is checked if the attribute id already exists on the type
                // (e.g. defined at type or inherited from another base type)
                if (!originTypeGraph.TryAddAttribute(ckTypeAttributeGraph))
                {
                    operationResult.AddMessage(
                        MessageCodes.CkTypeIdAttributeIdNotUniqueByInheritance(
                            originFileResolver.Resolve(originTypeGraph.CkTypeId),
                            baseCkType.CkTypeId, typeAttribute.CkAttributeId,
                            originTypeGraph.CkTypeId));
                }
            }
        }

        // Add the current type's associations and attributes
        foreach (var typeAssociation in originTypeGraph.Associations.DefinedAssociations)
        {
            // Check if the association role exists - ckModelGraph already contains all association roles
            if (!ckModelGraph.AssociationRoles.TryGetValue(typeAssociation.CkRoleId, out var ckAssociationRole))
            {
                operationResult.AddMessage(MessageCodes.CkTypeIdAssociationRoleIdUnknown(
                    originFileResolver.Resolve(originTypeGraph.CkTypeId),
                    originTypeGraph.CkTypeId, typeAssociation.CkRoleId));
                continue;
            }

            var targetCkTypeGraph =
                GetAndUpdateTargetCkTypeGraph(handledTypesHashSet, ckModelGraph, originTypeGraph, typeAssociation,
                    originFileResolver,
                    operationResult);

            // Check if there is a duplicate association defined at the same type.
            if (originTypeGraph.Associations.Out.Owned.Any(x =>
                    x.CkRoleId == typeAssociation.CkRoleId && x.TargetCkTypeId == typeAssociation.TargetCkTypeId))
            {
                operationResult.AddMessage(MessageCodes.CkTypeIdAssociationNotUnique(
                    originFileResolver.Resolve(originTypeGraph.CkTypeId),
                    originTypeGraph.CkTypeId, typeAssociation.CkRoleId, typeAssociation.TargetCkTypeId));
                continue;
            }

            // Check if there is the same association role defined in a base type with a target to the same target type inheritance chain
            var duplicateTypeAssociations = originTypeGraph.BaseTypes.SelectMany(inh =>
            {
                var baseCkTypeGraph = GetAndUpdateTypeGraph(handledTypesHashSet, ckModelGraph, inh.BaseCkTypeId,
                    originFileResolver,
                    operationResult);

                return baseCkTypeGraph.Associations.Out.Owned.Where(x =>
                        x.CkRoleId == typeAssociation.CkRoleId && originTypeGraph.BaseTypes.Any(y =>
                            y.BaseCkTypeId == x.TargetCkTypeId))
                    .Select(s => new { BaseCkTypeGraph = baseCkTypeGraph, s.TargetCkTypeId });
            }).ToList();

            if (duplicateTypeAssociations.Any())
            {
                foreach (var duplicateTypeAssociation in duplicateTypeAssociations)
                {
                    operationResult.AddMessage(MessageCodes.CkTypeIdMultipleOutgoingAssociationRepresentingSameRole(
                        originFileResolver.Resolve(originTypeGraph.CkTypeId),
                        originTypeGraph.CkTypeId,
                        typeAssociation.CkRoleId, typeAssociation.TargetCkTypeId,
                        duplicateTypeAssociation.BaseCkTypeGraph.CkTypeId, duplicateTypeAssociation.TargetCkTypeId));
                }

                continue;
            }

            // Check if there are target attributes defined and if they are valid
            if (typeAssociation.TargetCkAttributeIds != null)
            {
                var invalidCkAttributeIds = typeAssociation.TargetCkAttributeIds.Where(a =>
                    targetCkTypeGraph.AllAttributes.All(b => b.Key != a)).ToList();

                invalidCkAttributeIds.ForEach(a =>
                {
                    operationResult.AddMessage(MessageCodes.CkTypeIdUnknownTargetAttributeIdForAssociation(
                        originFileResolver.Resolve(originTypeGraph.CkTypeId), originTypeGraph.CkTypeId,
                        typeAssociation.CkRoleId, a, typeAssociation.TargetCkTypeId));
                });

                if (invalidCkAttributeIds.Any())
                {
                    continue;
                }
            }

            var inboundAssociationGraph = new CkTypeAssociationGraph(ckAssociationRole.InboundName,
                ckAssociationRole.InboundMultiplicity, originTypeGraph.CkTypeId, typeAssociation);
            var outboundAssociationGraph = new CkTypeAssociationGraph(ckAssociationRole.OutboundName,
                ckAssociationRole.OutboundMultiplicity, originTypeGraph.CkTypeId, typeAssociation);
            targetCkTypeGraph.Associations.In.Owned.Add(inboundAssociationGraph);
            originTypeGraph.Associations.Out.Owned.Add(outboundAssociationGraph);
        }

        // Check if the attributes (=defined+inherited at type) have duplicate attribute names
        var duplicateAttributeNames = originTypeGraph.AllAttributes.Values.GroupBy(a => a.AttributeName)
            .Where(a => a.Count() > 1).ToList();
        if (duplicateAttributeNames.Count > 0)
        {
            operationResult.AddMessage(
                MessageCodes.CkTypeIdAttributeNameNotUniqueByInheritance(
                    originFileResolver.Resolve(originTypeGraph.CkTypeId),
                    originTypeGraph.CkTypeId,
                    string.Join(", ", duplicateAttributeNames.Select(a => a.Key))));
        }
    }

    private void GetDirectedRecordAttributes(CkModelGraph modelGraph,
        CkRecordGraph originRecordGraph, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        for (var i = originRecordGraph.BaseRecords.Count - 1; i >= 0; i--)
        {
            var ckGraphRecordInheritance = originRecordGraph.BaseRecords.ElementAt(i);
            var baseCkRecord = modelGraph.Records[ckGraphRecordInheritance.BaseCkRecordId];

            foreach (var typeAttribute in baseCkRecord.DefinedAttributes)
            {
                // Here is checked if the attribute id already exists on the record
                // (e.g. defined at record or inherited from another base record)
                var ckTypeAttributeGraph = baseCkRecord.AllAttributes[typeAttribute.CkAttributeId];
                if (!originRecordGraph.TryAddAttribute(ckTypeAttributeGraph))
                {
                    operationResult.AddMessage(
                        MessageCodes.CkRecordIdAttributeIdNotUniqueByInheritance(
                            originFileResolver.Resolve(baseCkRecord.CkRecordId),
                            baseCkRecord.CkRecordId, typeAttribute.CkAttributeId, originRecordGraph.CkRecordId));
                }
            }
        }

        // Check if the attributes (=defined+inherited at record) have duplicate attribute names
        var duplicateAttributeNames = originRecordGraph.AllAttributes.Values.GroupBy(a => a.AttributeName)
            .Where(a => a.Count() > 1).ToList();
        if (duplicateAttributeNames.Count > 0)
        {
            operationResult.AddMessage(
                MessageCodes.CkRecordIdAttributeNameNotUniqueByInheritance(
                    originFileResolver.Resolve(originRecordGraph.CkRecordId),
                    originRecordGraph.CkRecordId,
                    string.Join(", ", duplicateAttributeNames.Select(a => a.Key))));
        }
    }

    private CkTypeGraph GetAndUpdateTargetCkTypeGraph(HashSet<CkId<CkTypeId>> handledTypesHashSet,
        CkModelGraph ckModelGraph,
        CkTypeGraph typeGraph,
        CkTypeAssociationDto typeAssociation, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        if (!ckModelGraph.Types.ContainsKey(typeAssociation.TargetCkTypeId))
        {
            operationResult.AddMessage(MessageCodes.CkTypeIdUnknownTargetCkTypeIdForAssociation(
                originFileResolver.Resolve(typeGraph.CkTypeId),
                typeGraph.CkTypeId, typeAssociation.TargetCkTypeId, typeAssociation.CkRoleId,
                UnknownCkElementHint.ForType(ckModelGraph, typeAssociation.TargetCkTypeId)));
            throw ModelValidationException.UnknownCkTypeIdForAssociationTarget(typeGraph.CkTypeId,
                typeAssociation.CkRoleId, typeAssociation.TargetCkTypeId,
                UnknownCkElementHint.ForType(ckModelGraph, typeAssociation.TargetCkTypeId));
        }

        var targetCkTypeGraph = GetAndUpdateTypeGraph(handledTypesHashSet, ckModelGraph, typeAssociation.TargetCkTypeId,
            originFileResolver,
            operationResult);
        return targetCkTypeGraph;
    }

    private void BuildInheritedConfiguration(CkModelGraph modelGraph, HashSet<CkId<CkTypeId>> failedTypeIds,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var handledInheritanceHashSet = new HashSet<Tuple<CkId<CkTypeId>, CkId<CkTypeId>>>();
        foreach (var graphType in modelGraph.Types)
        {
            // Skip types that failed inheritance resolution
            if (failedTypeIds.Contains(graphType.Key))
            {
                continue;
            }

            List<CkTypeGraph> baseList = [];
            foreach (var ckGraphTypeInheritance in graphType.Value.BaseTypes.Reverse())
            {
                if (!modelGraph.Types.TryGetValue(ckGraphTypeInheritance.BaseCkTypeId, out var baseGraphType))
                {
                    continue;
                }

                if (!modelGraph.Types.TryGetValue(ckGraphTypeInheritance.InheritorCkTypeId,
                        out var inheritedGraphType))
                {
                    continue;
                }

                baseList.Add(baseGraphType);

                // Set the defining collection type id and merge index fields.
                if (baseGraphType.IsCollectionRoot)
                {
                    graphType.Value.SetDefiningCollectionCkTypeId(baseGraphType.CkTypeId);

                    baseGraphType.MergeTextIndexes(graphType.Value.Indexes);
                }

                // Ensure that we don't handle the same inheritance twice
                var tuple = new Tuple<CkId<CkTypeId>, CkId<CkTypeId>>(baseGraphType.CkTypeId,
                    inheritedGraphType.CkTypeId);
                // ReSharper disable once CanSimplifySetAddingWithSingleCall
                if (handledInheritanceHashSet.Contains(tuple))
                {
                    continue;
                }

                handledInheritanceHashSet.Add(tuple);
                baseList.ForEach(b => b.AddDerivedTypes(ckGraphTypeInheritance));

                // Add the owned associations but also the inherited ones
                foreach (var typeAssociation in baseGraphType.Associations.In.Owned)
                {
                    inheritedGraphType.Associations.In.Inherited.Add(typeAssociation);
                }

                foreach (var typeAssociation in baseGraphType.Associations.In.Inherited)
                {
                    inheritedGraphType.Associations.In.Inherited.Add(typeAssociation);
                }

                foreach (var typeAssociation in baseGraphType.Associations.Out.Owned)
                {
                    if (inheritedGraphType.Associations.Out.Inherited.Any(x =>
                            x.CkRoleId == typeAssociation.CkRoleId &&
                            x.TargetCkTypeId == typeAssociation.TargetCkTypeId))
                    {
                        operationResult.AddMessage(MessageCodes.CkTypeIdOutAssociationNotUniqueByInheritance(
                            originFileResolver.Resolve(inheritedGraphType.CkTypeId),
                            inheritedGraphType.CkTypeId,
                            typeAssociation.CkRoleId, typeAssociation.TargetCkTypeId));
                        continue;
                    }

                    inheritedGraphType.Associations.Out.Inherited.Add(typeAssociation);
                }

                foreach (var typeAssociation in baseGraphType.Associations.Out.Inherited)
                {
                    inheritedGraphType.Associations.Out.Inherited.Add(typeAssociation);
                }
            }
        }
    }

    private static IList<CkGraphTypeInheritance> GetBaseTypes(CkModelGraph modelGraph,
        CkId<CkTypeId> ckTypeId, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var ckTypeIds = new List<CkGraphTypeInheritance>();

        var i = 0;
        CkId<CkTypeId>? currentCkTypeId = ckTypeId;
        CkId<CkTypeId> lastCkTypeId = ckTypeId;
        while (currentCkTypeId != null &&
               modelGraph.Types.TryGetValue(currentCkTypeId, out var currentCkType))
        {
            var baseCkTypeId = currentCkType.DerivedFromCkTypeId;

            if (i != 0)
            {
                if (currentCkType.IsFinal)
                {
                    operationResult.AddMessage(MessageCodes.DerivedFromCkTypeIdThatIsFinal(
                        originFileResolver.Resolve(ckTypeId),
                        currentCkTypeId, lastCkTypeId));
                    throw ModelValidationException.DerivedFromCkTypeIdThatIsFinal(currentCkTypeId, lastCkTypeId);
                }
            }

            if (baseCkTypeId != null)
            {
                ckTypeIds.Add(new CkGraphTypeInheritance(currentCkTypeId, baseCkTypeId, i++));
            }

            lastCkTypeId = currentCkTypeId;
            currentCkTypeId = baseCkTypeId;
        }

        if (currentCkTypeId != null)
        {
            operationResult.AddMessage(
                MessageCodes.UnknownCkTypeIdForInheritance(originFileResolver.Resolve(ckTypeId), currentCkTypeId));
            throw ModelValidationException.UnknownCkTypeIdForInheritance(currentCkTypeId);
        }

        if (!ckTypeIds.Any())
        {
            if (!CompilerStatics.WhiteListedCkTypeIds.Any(x => x.ModelId.Name == ckTypeId.ModelId.Name
                                                               && x.Key.Name == ckTypeId.ElementId.Name))
            {
                operationResult.AddMessage(
                    MessageCodes.InheritanceMissing(originFileResolver.Resolve(ckTypeId), ckTypeId.ElementId.Name));
                throw ModelValidationException.InheritanceMissing(ckTypeId.ElementId.Name);
            }
        }

        return ckTypeIds;
    }

    private static IList<CkGraphRecordInheritance> GetBaseRecords(CkModelGraph modelGraph,
        CkId<CkRecordId> ckRecordId, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var ckRecordIds = new List<CkGraphRecordInheritance>();

        var i = 0;
        CkId<CkRecordId>? currentCkRecordId = ckRecordId;
        CkId<CkRecordId> lastCkRecordId = ckRecordId;
        while (currentCkRecordId != null &&
               modelGraph.Records.TryGetValue(currentCkRecordId, out var currentCkType))
        {
            var baseCkRecordId = currentCkType.DerivedFromCkRecordId;

            if (i != 0)
            {
                if (currentCkType.IsFinal)
                {
                    operationResult.AddMessage(
                        MessageCodes.DerivedFromCkRecordIdThatIsFinal(originFileResolver.Resolve(ckRecordId),
                            currentCkRecordId, lastCkRecordId));
                    throw ModelValidationException.DerivedFromCkRecordIdThatIsFinal(currentCkRecordId, lastCkRecordId);
                }
            }

            if (baseCkRecordId != null)
            {
                ckRecordIds.Add(new CkGraphRecordInheritance(currentCkRecordId, baseCkRecordId, i++));
            }

            lastCkRecordId = currentCkRecordId;
            currentCkRecordId = baseCkRecordId;
        }

        if (currentCkRecordId != null)
        {
            operationResult.AddMessage(
                MessageCodes.UnknownCkRecordIdForInheritance(originFileResolver.Resolve(ckRecordId),
                    currentCkRecordId));
            throw ModelValidationException.UnknownCkRecordIdForInheritance(currentCkRecordId);
        }

        return ckRecordIds;
    }
}
