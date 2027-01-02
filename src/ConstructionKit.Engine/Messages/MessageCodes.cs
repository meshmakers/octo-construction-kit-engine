//------------------------------------------------------------------------------
// <auto-generate>
//     The code was generated from a template.
//
//     Modifications to this file may result in incorrect behavior and will be lost if
//     the code is regenerated.
// </auto-generated>
//------------------------------------------------------------------------------
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;

namespace Meshmakers.Octo.ConstructionKit.Engine.Messages;

/// <summary>
/// Defines possible messages for:
/// Information
/// Warnings
/// Errors
/// </summary>
[System.Diagnostics.DebuggerNonUserCodeAttribute()]
[System.Runtime.CompilerServices.CompilerGeneratedAttribute()]
internal static class MessageCodes
{
    // ReSharper disable once MemberCanBePrivate.Global
    internal static OperationMessage GetMessage(string messageKey, string? location, params object[] args)
    {
        if (!Templates.ContainsKey(messageKey))
        {
            throw new ArgumentOutOfRangeException($"Message with key '{messageKey}' does not exist.");
        }
        return Templates[messageKey].CreateMessage(location, args);
    }

    internal static OperationMessage UnknownCkModel(string? location, object modelId) =>
        GetMessage("UnknownCkModel", location, modelId);

    internal static OperationMessage UnknownAttributeOfCkTypeIdInSource(string? location, object ckAttributeId, object ckTypeId) =>
        GetMessage("UnknownAttributeOfCkTypeIdInSource", location, ckAttributeId, ckTypeId);

    internal static OperationMessage UnknownCkDerivedIdOfCkTypeIdInSource(string? location, object derivedCkTypeId, object ckTypeId) =>
        GetMessage("UnknownCkDerivedIdOfCkTypeIdInSource", location, derivedCkTypeId, ckTypeId);

    internal static OperationMessage UnknownAssociationRoleOfCkTypeIdInSource(string? location, object ckTypeId, object roleId) =>
        GetMessage("UnknownAssociationRoleOfCkTypeIdInSource", location, ckTypeId, roleId);

    internal static OperationMessage UnknownTargetCkTypeIdOfCkTypeIdInSource(string? location, object ckTypeId, object targetCkTypeId) =>
        GetMessage("UnknownTargetCkTypeIdOfCkTypeIdInSource", location, ckTypeId, targetCkTypeId);

    internal static OperationMessage AttributeIdNotUnique(string? location, object ckAttributeId) =>
        GetMessage("AttributeIdNotUnique", location, ckAttributeId);

    internal static OperationMessage AssociationRoleIdNotUnique(string? location, object ckAssociationId) =>
        GetMessage("AssociationRoleIdNotUnique", location, ckAssociationId);

    internal static OperationMessage TypeIdNotUnique(string? location, object ckTypeId) =>
        GetMessage("TypeIdNotUnique", location, ckTypeId);

    internal static OperationMessage InheritanceMissing(string? location, object ckTypeId) =>
        GetMessage("InheritanceMissing", location, ckTypeId);

    internal static OperationMessage CircularDependency(string? location, object modelId, object dependentModelId) =>
        GetMessage("CircularDependency", location, modelId, dependentModelId);

    internal static OperationMessage UnknownCkTypeIdForInheritance(string? location, object ckTypeId) =>
        GetMessage("UnknownCkTypeIdForInheritance", location, ckTypeId);

    internal static OperationMessage CkTypeIdAttributeIdNotUniqueByInheritance(string? location, object ckTypeId, object ckAttributeId, object derivedCkTypeId) =>
        GetMessage("CkTypeIdAttributeIdNotUniqueByInheritance", location, ckTypeId, ckAttributeId, derivedCkTypeId);

    internal static OperationMessage CkTypeIdAttributeNameNotUniqueByInheritance(string? location, object ckTypeId, object attributeNames) =>
        GetMessage("CkTypeIdAttributeNameNotUniqueByInheritance", location, ckTypeId, attributeNames);

    internal static OperationMessage CkTypeIdAssociationNotUnique(string? location, object ckTypeId, object ckAssociationId, object targetCkTypeId) =>
        GetMessage("CkTypeIdAssociationNotUnique", location, ckTypeId, ckAssociationId, targetCkTypeId);

    internal static OperationMessage CkTypeIdAttributeNameNotUnique(string? location, object ckTypeId, object attributeName) =>
        GetMessage("CkTypeIdAttributeNameNotUnique", location, ckTypeId, attributeName);

    internal static OperationMessage CkTypeIdAttributeIdNotUnique(string? location, object ckTypeId, object ckAttributeId) =>
        GetMessage("CkTypeIdAttributeIdNotUnique", location, ckTypeId, ckAttributeId);

    internal static OperationMessage CkTypeIdOutAssociationNotUniqueByInheritance(string? location, object ckTypeId, object ckAssociationId, object targetCkTypeId) =>
        GetMessage("CkTypeIdOutAssociationNotUniqueByInheritance", location, ckTypeId, ckAssociationId, targetCkTypeId);

    internal static OperationMessage CkTypeIdUnknownTargetCkTypeIdForAssociation(string? location, object originCkTypeId, object targetCkTypeId, object roleId, object hint) =>
        GetMessage("CkTypeIdUnknownTargetCkTypeIdForAssociation", location, originCkTypeId, targetCkTypeId, roleId, hint);

    internal static OperationMessage CkTypeIdUnknown(string? location, object ckTypeId, object hint) =>
        GetMessage("CkTypeIdUnknown", location, ckTypeId, hint);

    internal static OperationMessage CkTypeIdMultipleOutgoingAssociationRepresentingSameRole(string? location, object ckTypeId, object ckAssociationId, object targetCkTypeId, object otherCkTypeId, object otherTargetCkTypeId) =>
        GetMessage("CkTypeIdMultipleOutgoingAssociationRepresentingSameRole", location, ckTypeId, ckAssociationId, targetCkTypeId, otherCkTypeId, otherTargetCkTypeId);

    internal static OperationMessage DerivedFromCkTypeIdThatIsFinal(string? location, object baseCkTypeId, object derivedTypeId) =>
        GetMessage("DerivedFromCkTypeIdThatIsFinal", location, baseCkTypeId, derivedTypeId);

    internal static OperationMessage DirectoryMustBeEmpty(string? location) =>
        GetMessage("DirectoryMustBeEmpty", location);
    internal static OperationMessage ModelIdContainsInvalidCharacters(string? location, object modelId) =>
        GetMessage("ModelIdContainsInvalidCharacters", location, modelId);

    internal static OperationMessage CkTypeIdContainsInvalidCharacters(string? location, object ckTypeId) =>
        GetMessage("CkTypeIdContainsInvalidCharacters", location, ckTypeId);

    internal static OperationMessage CkAttributeIdContainsInvalidCharacters(string? location, object ckAttributeId) =>
        GetMessage("CkAttributeIdContainsInvalidCharacters", location, ckAttributeId);

    internal static OperationMessage CkAssociationIdContainsInvalidCharacters(string? location, object ckAssociationId) =>
        GetMessage("CkAssociationIdContainsInvalidCharacters", location, ckAssociationId);

    internal static OperationMessage SchemaValidationError(string? location, object path, object errorMessage) =>
        GetMessage("SchemaValidationError", location, path, errorMessage);

    internal static OperationMessage DirectoryDoesNotExist(string? location) =>
        GetMessage("DirectoryDoesNotExist", location);
    internal static OperationMessage FileDoesNotExist(string? location) =>
        GetMessage("FileDoesNotExist", location);
    internal static OperationMessage SelectionValueNotUnique(string? location, object ckEnumId, object key) =>
        GetMessage("SelectionValueNotUnique", location, ckEnumId, key);

    internal static OperationMessage CkRecordIdUndefined(string? location, object ckAttributeId) =>
        GetMessage("CkRecordIdUndefined", location, ckAttributeId);

    internal static OperationMessage CkRecordIdContainsInvalidCharacters(string? location, object ckRecordId) =>
        GetMessage("CkRecordIdContainsInvalidCharacters", location, ckRecordId);

    internal static OperationMessage RecordIdNotUnique(string? location, object ckRecordId) =>
        GetMessage("RecordIdNotUnique", location, ckRecordId);

    internal static OperationMessage CkRecordIdUnknown(string? location, object ckRecordId, object hint) =>
        GetMessage("CkRecordIdUnknown", location, ckRecordId, hint);

    internal static OperationMessage UnknownCkRecordIdForInheritance(string? location, object ckRecordId) =>
        GetMessage("UnknownCkRecordIdForInheritance", location, ckRecordId);

    internal static OperationMessage DerivedFromCkRecordIdThatIsFinal(string? location, object baseCkRecordId, object derivedCkRecordId) =>
        GetMessage("DerivedFromCkRecordIdThatIsFinal", location, baseCkRecordId, derivedCkRecordId);

    internal static OperationMessage CkRecordIdAttributeNameNotUnique(string? location, object ckRecordId, object attributeName) =>
        GetMessage("CkRecordIdAttributeNameNotUnique", location, ckRecordId, attributeName);

    internal static OperationMessage CkRecordIdAttributeIdNotUniqueByInheritance(string? location, object ckRecordId, object ckAttributeId, object derivedCkRecordId) =>
        GetMessage("CkRecordIdAttributeIdNotUniqueByInheritance", location, ckRecordId, ckAttributeId, derivedCkRecordId);

    internal static OperationMessage CkRecordIdAttributeIdNotUnique(string? location, object ckRecordId, object ckAttributeId) =>
        GetMessage("CkRecordIdAttributeIdNotUnique", location, ckRecordId, ckAttributeId);

    internal static OperationMessage CkRecordIdAttributeNameNotUniqueByInheritance(string? location, object ckRecordId, object attributeNames) =>
        GetMessage("CkRecordIdAttributeNameNotUniqueByInheritance", location, ckRecordId, attributeNames);

    internal static OperationMessage AttributeUsesUnknownCkRecordId(string? location, object ckAttributeId, object ckRecordId) =>
        GetMessage("AttributeUsesUnknownCkRecordId", location, ckAttributeId, ckRecordId);

    internal static OperationMessage UnknownAttributeOfCkRecordIdInSource(string? location, object ckAttributeId, object ckRecordId) =>
        GetMessage("UnknownAttributeOfCkRecordIdInSource", location, ckAttributeId, ckRecordId);

    internal static OperationMessage UnknownDerivedFromCkRecordIdInSource(string? location, object derivedCkRecordId, object ckRecordId) =>
        GetMessage("UnknownDerivedFromCkRecordIdInSource", location, derivedCkRecordId, ckRecordId);

    internal static OperationMessage CkEnumIdContainsInvalidCharacters(string? location, object ckEnumId) =>
        GetMessage("CkEnumIdContainsInvalidCharacters", location, ckEnumId);

    internal static OperationMessage EnumIdNotUnique(string? location, object ckEnumId) =>
        GetMessage("EnumIdNotUnique", location, ckEnumId);

    internal static OperationMessage CkEnumIdUndefined(string? location, object ckAttributeId) =>
        GetMessage("CkEnumIdUndefined", location, ckAttributeId);

    internal static OperationMessage CkTypeIdUnknownTargetAttributeIdForAssociation(string? location, object originCkTypeId, object roleId, object targetCkAttributeId, object targetCkTypeId) =>
        GetMessage("CkTypeIdUnknownTargetAttributeIdForAssociation", location, originCkTypeId, roleId, targetCkAttributeId, targetCkTypeId);

    internal static OperationMessage CkTypeIdAssociationRoleIdUnknown(string? location, object ckTypeId, object ckAssociationId) =>
        GetMessage("CkTypeIdAssociationRoleIdUnknown", location, ckTypeId, ckAssociationId);

    internal static OperationMessage CkAssociationRoleAttributeNameNotUnique(string? location, object ckAssociationRole, object attributeName) =>
        GetMessage("CkAssociationRoleAttributeNameNotUnique", location, ckAssociationRole, attributeName);

    internal static OperationMessage CkAssociationRoleAttributeIdNotUnique(string? location, object ckAssociationRole, object ckAttributeId) =>
        GetMessage("CkAssociationRoleAttributeIdNotUnique", location, ckAssociationRole, ckAttributeId);

    internal static OperationMessage CkAttributeIdNotFoundAtType(string? location, object ckAttributeId, object ckTypeId) =>
        GetMessage("CkAttributeIdNotFoundAtType", location, ckAttributeId, ckTypeId);

    internal static OperationMessage CkAttributeIdNotFoundAtRecord(string? location, object ckAttributeId, object ckRecordId) =>
        GetMessage("CkAttributeIdNotFoundAtRecord", location, ckAttributeId, ckRecordId);

    internal static OperationMessage DisplayRuleSyntaxInvalid(string? location, object ruleProperty, object ckTypeId, object errorMessage) =>
        GetMessage("DisplayRuleSyntaxInvalid", location, ruleProperty, ckTypeId, errorMessage);

    internal static OperationMessage DisplayRuleAttributePathUnknown(string? location, object ruleProperty, object ckTypeId, object attributePath) =>
        GetMessage("DisplayRuleAttributePathUnknown", location, ruleProperty, ckTypeId, attributePath);

    internal static OperationMessage OwnerAttributeInvalid(string? location, object ckTypeId, object ownerAttributePath, object reason) =>
        GetMessage("OwnerAttributeInvalid", location, ckTypeId, ownerAttributePath, reason);

    internal static OperationMessage FileContainsNoModel(string? location) =>
        GetMessage("FileContainsNoModel", location);
    internal static OperationMessage NoImportsFound(string? location) =>
        GetMessage("NoImportsFound", location);
    internal static OperationMessage EnumIsNotExtensibleButContainsExtension(string? location, object ckEnumId) =>
        GetMessage("EnumIsNotExtensibleButContainsExtension", location, ckEnumId);

    internal static OperationMessage EnumNameMayNotContainWhitespaceSpecialCharacters(string? location, object ckEnumId, object CKEnumKey) =>
        GetMessage("EnumNameMayNotContainWhitespaceSpecialCharacters", location, ckEnumId, CKEnumKey);

    internal static OperationMessage EnumNameMyNotBeEmpty(string? location, object ckEnumId, object CKEnumKey) =>
        GetMessage("EnumNameMyNotBeEmpty", location, ckEnumId, CKEnumKey);

    internal static OperationMessage EnumKeyMayNotBeNegative(string? location, object ckEnumId, object CKEnumKey) =>
        GetMessage("EnumKeyMayNotBeNegative", location, ckEnumId, CKEnumKey);

    internal static OperationMessage AttributeUsesUnknownCkEnumId(string? location, object ckAttributeId, object ckEnumId) =>
        GetMessage("AttributeUsesUnknownCkEnumId", location, ckAttributeId, ckEnumId);

    internal static OperationMessage AttributeIsEnumButValueIsNotSet(string? location, object ckAttributeId) =>
        GetMessage("AttributeIsEnumButValueIsNotSet", location, ckAttributeId);

    internal static OperationMessage AttributeIsRecordButValueIsNotSet(string? location, object ckAttributeId) =>
        GetMessage("AttributeIsRecordButValueIsNotSet", location, ckAttributeId);

    internal static OperationMessage VariableUnknown(string? location, object variableName) =>
        GetMessage("VariableUnknown", location, variableName);

    internal static OperationMessage MigrationMetaParseError(string? location, object errorMessage) =>
        GetMessage("MigrationMetaParseError", location, errorMessage);

    internal static OperationMessage MigrationScriptNotFound(string? location) =>
        GetMessage("MigrationScriptNotFound", location);

    internal static OperationMessage MigrationScriptParseError(string? location, object errorMessage) =>
        GetMessage("MigrationScriptParseError", location, errorMessage);

    internal static OperationMessage MultipleVersionsOfCkModelResolved(string? location, object modelName, object versions, object origins) =>
        GetMessage("MultipleVersionsOfCkModelResolved", location, modelName, versions, origins);

    internal static OperationMessage SecretAttributeHasDefaultValues(string? location, object ckAttributeId) =>
        GetMessage("SecretAttributeHasDefaultValues", location, ckAttributeId);

    internal static OperationMessage SecretAttributeAssignmentInvalid(string? location, object ckElementId, object attributeName, object ckAttributeId, object reason) =>
        GetMessage("SecretAttributeAssignmentInvalid", location, ckElementId, attributeName, ckAttributeId, reason);

    internal static OperationMessage SecretAttributeOwnershipNotSecret(string? location, object ckElementId, object attributeName, object ownership) =>
        GetMessage("SecretAttributeOwnershipNotSecret", location, ckElementId, attributeName, ownership);

    internal static OperationMessage SecretAttributeIndexed(string? location, object ckTypeId, object attributePath) =>
        GetMessage("SecretAttributeIndexed", location, ckTypeId, attributePath);

    internal static OperationMessage SecretAttributeReferencedByDisplayRule(string? location, object ruleProperty, object ckTypeId, object attributePath) =>
        GetMessage("SecretAttributeReferencedByDisplayRule", location, ruleProperty, ckTypeId, attributePath);

    internal static OperationMessage SecretAttributeRequiresSystemDependency(string? location, object modelId, object minimumVersion, object declaredDependency) =>
        GetMessage("SecretAttributeRequiresSystemDependency", location, modelId, minimumVersion, declaredDependency);

    internal static OperationMessage RecordWithSecretRequiresRecordKey(string? location, object ckRecordId, object secretAttributes) =>
        GetMessage("RecordWithSecretRequiresRecordKey", location, ckRecordId, secretAttributes);

    internal static OperationMessage RecordKeyInvalid(string? location, object ckRecordId, object recordKey, object reason) =>
        GetMessage("RecordKeyInvalid", location, ckRecordId, recordKey, reason);

    internal static OperationMessage CkLanguageFeatureRequiresV2(string? location, object modelId, object feature, object element, object ckLanguage) =>
        GetMessage("CkLanguageFeatureRequiresV2", location, modelId, feature, element, ckLanguage);

    internal static OperationMessage CkLanguageNotSupported(string? location, object modelId, object ckLanguage, object maxCkLanguage) =>
        GetMessage("CkLanguageNotSupported", location, modelId, ckLanguage, maxCkLanguage);

    internal static OperationMessage CkInterfaceIdNotUnique(string? location, object ckInterfaceId) =>
        GetMessage("CkInterfaceIdNotUnique", location, ckInterfaceId);

    internal static OperationMessage CkInterfaceNameCollidesWithType(string? location, object ckInterfaceId, object ckTypeId) =>
        GetMessage("CkInterfaceNameCollidesWithType", location, ckInterfaceId, ckTypeId);

    internal static OperationMessage CkInterfaceAttributeUnknown(string? location, object attributeName, object ckInterfaceId, object ckAttributeId) =>
        GetMessage("CkInterfaceAttributeUnknown", location, attributeName, ckInterfaceId, ckAttributeId);

    internal static OperationMessage ImplementsUnknownCkInterface(string? location, object ckTypeId, object ckInterfaceId) =>
        GetMessage("ImplementsUnknownCkInterface", location, ckTypeId, ckInterfaceId);

    internal static OperationMessage CkInterfaceMemberMissing(string? location, object ckTypeId, object ckInterfaceId, object ckAttributeId, object attributeName) =>
        GetMessage("CkInterfaceMemberMissing", location, ckTypeId, ckInterfaceId, ckAttributeId, attributeName);

    internal static OperationMessage CkInterfaceMemberMultiplicityMismatch(string? location, object ckTypeId, object ckInterfaceId, object ckAttributeId, object attributeName) =>
        GetMessage("CkInterfaceMemberMultiplicityMismatch", location, ckTypeId, ckInterfaceId, ckAttributeId, attributeName);

    internal static OperationMessage CkInterfaceMemberNameMismatch(string? location, object ckTypeId, object ckInterfaceId, object ckAttributeId, object assignedName, object attributeName) =>
        GetMessage("CkInterfaceMemberNameMismatch", location, ckTypeId, ckInterfaceId, ckAttributeId, assignedName, attributeName);

    internal static OperationMessage CkInterfaceMemberHidden(string? location, object ckTypeId, object ckInterfaceId, object ckAttributeId, object attributeName) =>
        GetMessage("CkInterfaceMemberHidden", location, ckTypeId, ckInterfaceId, ckAttributeId, attributeName);

    internal static OperationMessage CkMethodIdNotUnique(string? location, object methodId, object ckTypeId, object reason) =>
        GetMessage("CkMethodIdNotUnique", location, methodId, ckTypeId, reason);

    internal static OperationMessage CkMethodParameterInvalid(string? location, object methodId, object ckTypeId, object reason) =>
        GetMessage("CkMethodParameterInvalid", location, methodId, ckTypeId, reason);

    internal static OperationMessage CkMethodNameReserved(string? location, object methodId, object ckTypeId, object methodName) =>
        GetMessage("CkMethodNameReserved", location, methodId, ckTypeId, methodName);

    internal static OperationMessage CkMethodErrorCodeInvalid(string? location, object code, object methodId, object ckTypeId, object reason) =>
        GetMessage("CkMethodErrorCodeInvalid", location, code, methodId, ckTypeId, reason);

    internal static OperationMessage CkMethodAuthorizationInvalid(string? location, object methodId, object ckTypeId, object reason) =>
        GetMessage("CkMethodAuthorizationInvalid", location, methodId, ckTypeId, reason);

    internal static OperationMessage CkInterfaceMemberNotUnique(string? location, object ckInterfaceId, object what, object value) =>
        GetMessage("CkInterfaceMemberNotUnique", location, ckInterfaceId, what, value);

    internal static OperationMessage RestrictedAttributeInDerivedRule(string? location, object ruleProperty, object path, object ckTypeId, object attributeName, object access) =>
        GetMessage("RestrictedAttributeInDerivedRule", location, ruleProperty, path, ckTypeId, attributeName, access);

    internal static OperationMessage CkModelRequiresNewerEngine(string? location, object modelId, object minEngineVersion, object engineVersion) =>
        GetMessage("CkModelRequiresNewerEngine", location, modelId, minEngineVersion, engineVersion);

    internal static OperationMessage HiddenAttributeIndexed(string? location, object indexType, object ckTypeId, object attributeName, object attributePath) =>
        GetMessage("HiddenAttributeIndexed", location, indexType, ckTypeId, attributeName, attributePath);

    internal static OperationMessage HiddenAttributeAutoCompleteValues(string? location, object attributeName, object ckElementId) =>
        GetMessage("HiddenAttributeAutoCompleteValues", location, attributeName, ckElementId);

    internal static OperationMessage HiddenAttributeOnAssociationRole(string? location, object ckRoleId, object attributeName) =>
        GetMessage("HiddenAttributeOnAssociationRole", location, ckRoleId, attributeName);

    internal static OperationMessage UnknownIndexAttributePath(string? location, object indexType, object ckTypeId, object attributePath, object segment) =>
        GetMessage("UnknownIndexAttributePath", location, indexType, ckTypeId, attributePath, segment);

    internal static OperationMessage CkReferenceToInternalElement(string? location, object element, object kind, object referencedElement) =>
        GetMessage("CkReferenceToInternalElement", location, element, kind, referencedElement);

    internal static OperationMessage CkElementNotDerivable(string? location, object kind, object element, object baseElement) =>
        GetMessage("CkElementNotDerivable", location, kind, element, baseElement);

    internal static OperationMessage CkInterfaceExtendsInvalid(string? location, object ckInterfaceId, object extendedInterfaceId, object reason) =>
        GetMessage("CkInterfaceExtendsInvalid", location, ckInterfaceId, extendedInterfaceId, reason);

    internal static OperationMessage CkInterfaceMemberConflict(string? location, object ckInterfaceId, object reason) =>
        GetMessage("CkInterfaceMemberConflict", location, ckInterfaceId, reason);

    internal static OperationMessage CkInterfaceAssociationInvalid(string? location, object ckRoleId, object ckInterfaceId, object reason) =>
        GetMessage("CkInterfaceAssociationInvalid", location, ckRoleId, ckInterfaceId, reason);

    internal static OperationMessage CkInterfaceAssociationMissing(string? location, object ckTypeId, object ckInterfaceId, object ckRoleId, object target, object multiplicity) =>
        GetMessage("CkInterfaceAssociationMissing", location, ckTypeId, ckInterfaceId, ckRoleId, target, multiplicity);

    internal static OperationMessage CkInterfaceMethodConflict(string? location, object ckTypeId, object methodId, object ckInterfaceId, object difference) =>
        GetMessage("CkInterfaceMethodConflict", location, ckTypeId, methodId, ckInterfaceId, difference);

    internal static OperationMessage CkInterfaceHasNoMembers(string? location, object ckInterfaceId) =>
        GetMessage("CkInterfaceHasNoMembers", location, ckInterfaceId);

    internal static OperationMessage CkInterfaceDeprecated(string? location, object element, object ckInterfaceId) =>
        GetMessage("CkInterfaceDeprecated", location, element, ckInterfaceId);

    internal static OperationMessage UnknownTargetCkInterfaceOfAssociation(string? location, object ckRoleId, object ckTypeId, object ckInterfaceId) =>
        GetMessage("UnknownTargetCkInterfaceOfAssociation", location, ckRoleId, ckTypeId, ckInterfaceId);

    internal static OperationMessage CkMethodGeneratedNameCollision(string? location, object first, object second, object modelId, object generatedName) =>
        GetMessage("CkMethodGeneratedNameCollision", location, first, second, modelId, generatedName);

    internal static OperationMessage CkElementsInWrongFolder(string? location, object file, object key, object expectedFolder) =>
        GetMessage("CkElementsInWrongFolder", location, file, key, expectedFolder);

    internal static OperationMessage InvalidCompatibilityAcknowledge(string? location, object modelId, object index, object reason) =>
        GetMessage("InvalidCompatibilityAcknowledge", location, modelId, index, reason);

    internal static OperationMessage CkInconsistentVisibility(string? location, object element, object reason) =>
        GetMessage("CkInconsistentVisibility", location, element, reason);

    internal static OperationMessage CkMethodHandlerInvalid(string? location, object methodId, object ckTypeId, object reason) =>
        GetMessage("CkMethodHandlerInvalid", location, methodId, ckTypeId, reason);

    internal static OperationMessage CkMethodPipelineSensitiveParameter(string? location, object methodId, object ckTypeId, object parameters) =>
        GetMessage("CkMethodPipelineSensitiveParameter", location, methodId, ckTypeId, parameters);

    internal static OperationMessage CkMethodReplacesGenericCreateInvalid(string? location, object methodId, object ckTypeId, object reason, object explanation) =>
        GetMessage("CkMethodReplacesGenericCreateInvalid", location, methodId, ckTypeId, reason, explanation);

    internal static OperationMessage CkMethodPipelineSensitiveResult(string? location, object methodId, object ckTypeId) =>
        GetMessage("CkMethodPipelineSensitiveResult", location, methodId, ckTypeId);

    internal static OperationMessage CkMethodDataAccessInvalid(string? location, object methodId, object ckTypeId, object reason) =>
        GetMessage("CkMethodDataAccessInvalid", location, methodId, ckTypeId, reason);

    internal static OperationMessage BlueprintSeedCreateReplacedByMethod(string? location, object rtId, object ckTypeId, object methodId, object reason) =>
        GetMessage("BlueprintSeedCreateReplacedByMethod", location, rtId, ckTypeId, methodId, reason);

    internal static OperationMessage ImportRtCreateReplacedByMethod(string? location, object rtId, object ckTypeId, object methodId, object reason) =>
        GetMessage("ImportRtCreateReplacedByMethod", location, rtId, ckTypeId, methodId, reason);

    internal static OperationMessage ExportedRecordDropsRequiredMember(string? location, object ckElementId, object attributeName, object ckRecordId, object memberPath, object memberOwnership) =>
        GetMessage("ExportedRecordDropsRequiredMember", location, ckElementId, attributeName, ckRecordId, memberPath, memberOwnership);

    internal static OperationMessage RtAttributeWriteRestricted(string? location, object rtId, object ckTypeId, object attributePath) =>
        GetMessage("RtAttributeWriteRestricted", location, rtId, ckTypeId, attributePath);

    internal static OperationMessage RtIdentityOwnedWriteRestricted(string? location, object rtId, object ckTypeId, object path) =>
        GetMessage("RtIdentityOwnedWriteRestricted", location, rtId, ckTypeId, path);

    internal static OperationMessage RtRecordMemberNotPreservable(string? location, object rtId, object ckTypeId, object path) =>
        GetMessage("RtRecordMemberNotPreservable", location, rtId, ckTypeId, path);

    internal static OperationMessage CkMethodModeInvalid(string? location, object methodId, object ckTypeId, object reason) =>
        GetMessage("CkMethodModeInvalid", location, methodId, ckTypeId, reason);

    internal static OperationMessage CkTypeWriteAccessInvalid(string? location, object ckTypeId, object reason) =>
        GetMessage("CkTypeWriteAccessInvalid", location, ckTypeId, reason);

    internal static OperationMessage RtTypeWriteAccessDenied(string? location, object operation, object rtId, object ckTypeId, object restrictingCkTypeId, object principalKind, object channel, object principals, object channels) =>
        GetMessage("RtTypeWriteAccessDenied", location, operation, rtId, ckTypeId, restrictingCkTypeId, principalKind, channel, principals, channels);

    internal static OperationMessage CkModelSystemReferenceMismatch(string? location, object modelId, object referencedModelId, object installedModelId) =>
        GetMessage("CkModelSystemReferenceMismatch", location, modelId, referencedModelId, installedModelId);

    internal static OperationMessage CkModelDependencyNotResolvable(string? location, object modelId, object detail) =>
        GetMessage("CkModelDependencyNotResolvable", location, modelId, detail);

    internal static OperationMessage CkModelDraftUnreadable(string? location, object detail) =>
        GetMessage("CkModelDraftUnreadable", location, detail);

    internal static OperationMessage CkModelInlineDraftTooLarge(string? location, object detail) =>
        GetMessage("CkModelInlineDraftTooLarge", location, detail);

    internal static OperationMessage BlueprintManifestMissing(string? location, object fileName) =>
        GetMessage("BlueprintManifestMissing", location, fileName);

    internal static OperationMessage BlueprintManifestUnreadable(string? location, object detail) =>
        GetMessage("BlueprintManifestUnreadable", location, detail);

    internal static OperationMessage BlueprintIdMissing(string? location) =>
        GetMessage("BlueprintIdMissing", location);

    internal static OperationMessage BlueprintSeedDataFileMissing(string? location, object seedDataPath) =>
        GetMessage("BlueprintSeedDataFileMissing", location, seedDataPath);

    internal static OperationMessage BlueprintSeedDataFileOfSeveralMissing(string? location, object seedDataPath) =>
        GetMessage("BlueprintSeedDataFileOfSeveralMissing", location, seedDataPath);

    internal static OperationMessage BlueprintSeedDataPathAndPathsDeclared(string? location) =>
        GetMessage("BlueprintSeedDataPathAndPathsDeclared", location);

    internal static OperationMessage BlueprintSeedDataFileUnparsable(string? location, object detail) =>
        GetMessage("BlueprintSeedDataFileUnparsable", location, detail);

    internal static OperationMessage BlueprintSeedEntityDuplicateInFile(string? location, object identity) =>
        GetMessage("BlueprintSeedEntityDuplicateInFile", location, identity);

    internal static OperationMessage BlueprintSeedEntityDuplicateAcrossFiles(string? location, object identity, object declaredIn) =>
        GetMessage("BlueprintSeedEntityDuplicateAcrossFiles", location, identity, declaredIn);

    internal static OperationMessage BlueprintSeedDataFileUnreferenced(string? location, object seedDataPath) =>
        GetMessage("BlueprintSeedDataFileUnreferenced", location, seedDataPath);

    internal static OperationMessage BlueprintSeedRtIdReusedAcrossTypes(string? location, object rtId, object identity, object otherIdentity) =>
        GetMessage("BlueprintSeedRtIdReusedAcrossTypes", location, rtId, identity, otherIdentity);

    internal static OperationMessage BlueprintSeedSecretValue(string? location, object identity, object attributeId) =>
        GetMessage("BlueprintSeedSecretValue", location, identity, attributeId);

    internal static OperationMessage BlueprintSecretLintModelUnresolved(string? location, object modelId) =>
        GetMessage("BlueprintSecretLintModelUnresolved", location, modelId);

    internal static OperationMessage BlueprintCkModelDependencyNameMissing(string? location) =>
        GetMessage("BlueprintCkModelDependencyNameMissing", location);

    internal static OperationMessage BlueprintCkModelDependencyNotInCatalogs(string? location, object modelId, object versionRange, object catalogs) =>
        GetMessage("BlueprintCkModelDependencyNotInCatalogs", location, modelId, versionRange, catalogs);

    internal static OperationMessage BlueprintCkModelDependencyNoMinimumVersion(string? location, object modelId, object versionRange) =>
        GetMessage("BlueprintCkModelDependencyNoMinimumVersion", location, modelId, versionRange);

    internal static OperationMessage BlueprintCkModelDependenciesNotChecked(string? location, object reason) =>
        GetMessage("BlueprintCkModelDependenciesNotChecked", location, reason);

    internal static OperationMessage BlueprintCkModelDependencyNotCheckable(string? location, object modelId, object versionRange, object reason) =>
        GetMessage("BlueprintCkModelDependencyNotCheckable", location, modelId, versionRange, reason);

    internal static OperationMessage BlueprintDraftUnreadable(string? location, object detail) =>
        GetMessage("BlueprintDraftUnreadable", location, detail);

    internal static OperationMessage RtReleasedDocumentLocked(string? location, object rtId, object ckTypeId, object state, object numberRange, object operation, object changes, object changeableAttributes) =>
        GetMessage("RtReleasedDocumentLocked", location, rtId, ckTypeId, state, numberRange, operation, changes, changeableAttributes);

    internal static OperationMessage RtStornoOfUnreleasedDocument(string? location, object stornoRtId, object stornoCkTypeId, object originalRtId, object originalCkTypeId) =>
        GetMessage("RtStornoOfUnreleasedDocument", location, stornoRtId, stornoCkTypeId, originalRtId, originalCkTypeId);

    internal static OperationMessage RtStornoOriginalAlreadyCancelled(string? location, object originalRtId, object originalCkTypeId, object existingStornoRtId, object stornoRtId) =>
        GetMessage("RtStornoOriginalAlreadyCancelled", location, originalRtId, originalCkTypeId, existingStornoRtId, stornoRtId);

    internal static OperationMessage RtStornoOfStorno(string? location, object originalRtId, object originalCkTypeId, object stornoRtId) =>
        GetMessage("RtStornoOfStorno", location, originalRtId, originalCkTypeId, stornoRtId);

    internal static OperationMessage RtStornoTypeNotConfigured(string? location, object stornoRtId, object stornoCkTypeId, object originalRtId, object originalCkTypeId, object configuredStornoCkTypeId) =>
        GetMessage("RtStornoTypeNotConfigured", location, stornoRtId, stornoCkTypeId, originalRtId, originalCkTypeId, configuredStornoCkTypeId);

    internal static OperationMessage RtDocumentAuditEntryAppendOnly(string? location, object rtId, object ckTypeId, object operation) =>
        GetMessage("RtDocumentAuditEntryAppendOnly", location, rtId, ckTypeId, operation);

    internal static OperationMessage RtReleasedDocumentNumberSupplied(string? location, object operation, object rtId, object ckTypeId, object value, object attributeName, object numberRange) =>
        GetMessage("RtReleasedDocumentNumberSupplied", location, operation, rtId, ckTypeId, value, attributeName, numberRange);

    internal static OperationMessage BlueprintSeedIdentityEdgeTargetMissing(string? location, object roleId, object origin, object target) =>
        GetMessage("BlueprintSeedIdentityEdgeTargetMissing", location, roleId, origin, target);

    internal static OperationMessage CkModelDraftDeclaresNoElements(string? location, object modelId, object detail) =>
        GetMessage("CkModelDraftDeclaresNoElements", location, modelId, detail);

    internal static OperationMessage CkModelDraftFileNotRead(string? location, object file, object detail) =>
        GetMessage("CkModelDraftFileNotRead", location, file, detail);

    internal static OperationMessage RtDefaultWriteDenied(string? location, object operation, object rtId, object ckTypeId, object writerRoles, object principalKind, object roles) =>
        GetMessage("RtDefaultWriteDenied", location, operation, rtId, ckTypeId, writerRoles, principalKind, roles);

    internal static OperationMessage RtTypeWriterRoleDenied(string? location, object operation, object rtId, object ckTypeId, object writerRoles, object principalKind, object roles) =>
        GetMessage("RtTypeWriterRoleDenied", location, operation, rtId, ckTypeId, writerRoles, principalKind, roles);

    internal static OperationMessage YamlDocumentRefused(string? location, object detail) =>
        GetMessage("YamlDocumentRefused", location, detail);

    internal static OperationMessage MigrationScriptPathNotAllowed(string? location, object scriptPath) =>
        GetMessage("MigrationScriptPathNotAllowed", location, scriptPath);

    internal static OperationMessage MigrationScriptPathsOmitted(string? location, object omitted) =>
        GetMessage("MigrationScriptPathsOmitted", location, omitted);

    private static readonly Dictionary<string, OperationMessageTemplate> Templates = new()
    {
        {
            "UnknownCkModel",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 1, "'{modelId}' is not a known construction kit model. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"modelId"})
        },
        {
            "UnknownAttributeOfCkTypeIdInSource",
             new OperationMessageTemplate(MessageLevel.Error,
                 2, "CkAttributeId '{ckAttributeId}' of CkTypeId '{ckTypeId}' does not exist. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"ckAttributeId", "ckTypeId"})
        },
        {
            "UnknownCkDerivedIdOfCkTypeIdInSource",
             new OperationMessageTemplate(MessageLevel.Error,
                 3, "Derived CkTypeId '{derivedCkTypeId}' of CkTypeId '{ckTypeId}' does not exist. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"derivedCkTypeId", "ckTypeId"})
        },
        {
            "UnknownAssociationRoleOfCkTypeIdInSource",
             new OperationMessageTemplate(MessageLevel.Error,
                 4, "CkTypeId '{ckTypeId}' defines unknown association role '{roleId}'. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"ckTypeId", "roleId"})
        },
        {
            "UnknownTargetCkTypeIdOfCkTypeIdInSource",
             new OperationMessageTemplate(MessageLevel.Error,
                 5, "CkTypeId '{ckTypeId}' defines unknown association role target CkTypeId '{targetCkTypeId}'. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"ckTypeId", "targetCkTypeId"})
        },
        {
            "AttributeIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 6, "CkAttributeId '{ckAttributeId}' is not unique.",
                 new [] {"ckAttributeId"})
        },
        {
            "AssociationRoleIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 7, "CkAssociationRoleId '{ckAssociationId}' is not unique.",
                 new [] {"ckAssociationId"})
        },
        {
            "TypeIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 8, "CkTypeId '{ckTypeId}' is not unique.",
                 new [] {"ckTypeId"})
        },
        {
            "InheritanceMissing",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 9, "CkTypeId '{ckTypeId}' has no inheritance definition. Ensure that attribute ckDerivedId is set.",
                 new [] {"ckTypeId"})
        },
        {
            "CircularDependency",
             new OperationMessageTemplate(MessageLevel.Error,
                 10, "CkModelId '{modelId}' has defined a dependency to '{dependentModelId}' that results to a circular dependencies.",
                 new [] {"modelId", "dependentModelId"})
        },
        {
            "UnknownCkTypeIdForInheritance",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 11, "CkTypeId '{ckTypeId}' is used as base type but is an unknown CkTypeId. This may happen because a dependency to another construction kit model is missing.",
                 new [] {"ckTypeId"})
        },
        {
            "CkTypeIdAttributeIdNotUniqueByInheritance",
             new OperationMessageTemplate(MessageLevel.Error,
                 12, "CkTypeId '{ckTypeId}' defines AttributeId '{ckAttributeId}' that violates at derived CkTypeId '{derivedCkTypeId}' the unique attribute id constraint.",
                 new [] {"ckTypeId", "ckAttributeId", "derivedCkTypeId"})
        },
        {
            "CkTypeIdAttributeNameNotUniqueByInheritance",
             new OperationMessageTemplate(MessageLevel.Error,
                 13, "CkTypeId '{ckTypeId}' defines attribute names '{attributeNames}' by inheritance that violates the unique attribute name constraint.",
                 new [] {"ckTypeId", "attributeNames"})
        },
        {
            "CkTypeIdAssociationNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 14, "CkTypeId '{ckTypeId}' defines AssociationRoleId '{ckAssociationId}' to CkTypeId '{targetCkTypeId}' that violates the unique association constraint",
                 new [] {"ckTypeId", "ckAssociationId", "targetCkTypeId"})
        },
        {
            "CkTypeIdAttributeNameNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 15, "CkTypeId '{ckTypeId}' defines attribute names '{attributeName}' that violates the unique attribute name constraint.",
                 new [] {"ckTypeId", "attributeName"})
        },
        {
            "CkTypeIdAttributeIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 16, "CkTypeId '{ckTypeId}' defines AttributeId(s) '{ckAttributeId}' that violates the unique attribute id constraint.",
                 new [] {"ckTypeId", "ckAttributeId"})
        },
        {
            "CkTypeIdOutAssociationNotUniqueByInheritance",
             new OperationMessageTemplate(MessageLevel.Error,
                 17, "CkTypeId '{ckTypeId}' defines an outgoing AssociationRoleId '{ckAssociationId}' to CkTypeId '{targetCkTypeId}' by inheritance that violates the unique association role id constraint",
                 new [] {"ckTypeId", "ckAssociationId", "targetCkTypeId"})
        },
        {
            "CkTypeIdUnknownTargetCkTypeIdForAssociation",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 18, "CkTypeId '{originCkTypeId}' defines a unknown target CkTypeId '{targetCkTypeId}' for role id '{roleId}'. {hint}",
                 new [] {"originCkTypeId", "targetCkTypeId", "roleId", "hint"})
        },
        {
            "CkTypeIdUnknown",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 19, "CkTypeId '{ckTypeId}' is unknown. {hint}",
                 new [] {"ckTypeId", "hint"})
        },
        {
            "CkTypeIdMultipleOutgoingAssociationRepresentingSameRole",
             new OperationMessageTemplate(MessageLevel.Error,
                 20, "CkTypeId '{ckTypeId}' defines an outgoing AssociationRoleId '{ckAssociationId}' to CkTypeId '{targetCkTypeId}'. This association is also defined between CkTypeId '{otherCkTypeId}' and target CkTypeId '{otherTargetCkTypeId}'.",
                 new [] {"ckTypeId", "ckAssociationId", "targetCkTypeId", "otherCkTypeId", "otherTargetCkTypeId"})
        },
        {
            "DerivedFromCkTypeIdThatIsFinal",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 21, "CkTypeId '{baseCkTypeId}' is final, but CkTypeId '{derivedTypeId}' is derived from it.",
                 new [] {"baseCkTypeId", "derivedTypeId"})
        },
        {
            "DirectoryMustBeEmpty",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 22, "Directory must be empty.",
                 new string[] {})
        },
        {
            "ModelIdContainsInvalidCharacters",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 23, "CkModelId '{modelId}' contains invalid characters. Allowed characters are A-Z, a-z, 0-9, . and _.",
                 new [] {"modelId"})
        },
        {
            "CkTypeIdContainsInvalidCharacters",
             new OperationMessageTemplate(MessageLevel.Error,
                 24, "CkTypeId '{ckTypeId}' contains invalid characters. Allowed characters are A-Z, a-z, 0-9, . and _.",
                 new [] {"ckTypeId"})
        },
        {
            "CkAttributeIdContainsInvalidCharacters",
             new OperationMessageTemplate(MessageLevel.Error,
                 25, "CkAttributeId '{ckAttributeId}' contains invalid characters. Allowed characters are A-Z, a-z, 0-9, . and _.",
                 new [] {"ckAttributeId"})
        },
        {
            "CkAssociationIdContainsInvalidCharacters",
             new OperationMessageTemplate(MessageLevel.Error,
                 26, "CkAssociationId '{ckAssociationId}' contains invalid characters. Allowed characters are A-Z, a-z, 0-9, . and _.",
                 new [] {"ckAssociationId"})
        },
        {
            "SchemaValidationError",
             new OperationMessageTemplate(MessageLevel.Error,
                 27, "Schema validation failed at '{path}'->'{errorMessage}'",
                 new [] {"path", "errorMessage"})
        },
        {
            "DirectoryDoesNotExist",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 28, "Directory does not exist.",
                 new string[] {})
        },
        {
            "FileDoesNotExist",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 29, "File does not exist.",
                 new string[] {})
        },
        {
            "SelectionValueNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 30, "CkEnumId '{ckEnumId}' has defined key '{key}' which is used several times.",
                 new [] {"ckEnumId", "key"})
        },
        {
            "CkRecordIdUndefined",
             new OperationMessageTemplate(MessageLevel.Error,
                 31, "CkAttributeId '{ckAttributeId}' is defined as Record, but the ValueCkRecordId is missing.",
                 new [] {"ckAttributeId"})
        },
        {
            "CkRecordIdContainsInvalidCharacters",
             new OperationMessageTemplate(MessageLevel.Error,
                 32, "CkRecordId '{ckRecordId}' contains invalid characters. Allowed characters are A-Z, a-z, 0-9, . and _.",
                 new [] {"ckRecordId"})
        },
        {
            "RecordIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 33, "RecordId '{ckRecordId}' is not unique.",
                 new [] {"ckRecordId"})
        },
        {
            "CkRecordIdUnknown",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 34, "CkRecordId '{ckRecordId}' is unknown. {hint}",
                 new [] {"ckRecordId", "hint"})
        },
        {
            "UnknownCkRecordIdForInheritance",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 35, "CkRecordId '{ckRecordId}' is used as base record type but is an unknown CkRecordId. This may happen because a dependency to another construction kit model is missing.",
                 new [] {"ckRecordId"})
        },
        {
            "DerivedFromCkRecordIdThatIsFinal",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 36, "CkRecordId '{baseCkRecordId}' is final, but CkRecordId '{derivedCkRecordId}' is derived from it.",
                 new [] {"baseCkRecordId", "derivedCkRecordId"})
        },
        {
            "CkRecordIdAttributeNameNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 37, "CkRecordId '{ckRecordId}' defines attribute name '{attributeName}' that violates the unique attribute name constraint.",
                 new [] {"ckRecordId", "attributeName"})
        },
        {
            "CkRecordIdAttributeIdNotUniqueByInheritance",
             new OperationMessageTemplate(MessageLevel.Error,
                 38, "CkRecordId '{ckRecordId}' defines AttributeId '{ckAttributeId}' that violates at derived CkRecordId '{derivedCkRecordId}' the unique attribute id constraint.",
                 new [] {"ckRecordId", "ckAttributeId", "derivedCkRecordId"})
        },
        {
            "CkRecordIdAttributeIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 39, "CkRecordId '{ckRecordId}' defines AttributeIds '{ckAttributeId}' that violates the unique attribute id constraint.",
                 new [] {"ckRecordId", "ckAttributeId"})
        },
        {
            "CkRecordIdAttributeNameNotUniqueByInheritance",
             new OperationMessageTemplate(MessageLevel.Error,
                 40, "CkRecordId '{ckRecordId}' defines attribute name '{attributeNames}' by inheritance that violates the unique attribute name constraint.",
                 new [] {"ckRecordId", "attributeNames"})
        },
        {
            "AttributeUsesUnknownCkRecordId",
             new OperationMessageTemplate(MessageLevel.Error,
                 41, "CkAttributeId '{ckAttributeId}' uses unknown CkRecordId '{ckRecordId}'. This may happen because a dependency to another construction kit model is missing.",
                 new [] {"ckAttributeId", "ckRecordId"})
        },
        {
            "UnknownAttributeOfCkRecordIdInSource",
             new OperationMessageTemplate(MessageLevel.Error,
                 42, "Attribute Id '{ckAttributeId}' of CkRecordId '{ckRecordId}' does not exist. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"ckAttributeId", "ckRecordId"})
        },
        {
            "UnknownDerivedFromCkRecordIdInSource",
             new OperationMessageTemplate(MessageLevel.Error,
                 43, "Derived CkRecordId '{derivedCkRecordId}' of CkRecordId '{ckRecordId}' does not exist. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"derivedCkRecordId", "ckRecordId"})
        },
        {
            "CkEnumIdContainsInvalidCharacters",
             new OperationMessageTemplate(MessageLevel.Error,
                 44, "CkEnumId '{ckEnumId}' contains invalid characters. Allowed characters are A-Z, a-z, 0-9, . and _.",
                 new [] {"ckEnumId"})
        },
        {
            "EnumIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 45, "CkEnumId '{ckEnumId}' is not unique.",
                 new [] {"ckEnumId"})
        },
        {
            "CkEnumIdUndefined",
             new OperationMessageTemplate(MessageLevel.Error,
                 46, "CkAttributeId '{ckAttributeId}' is defined as Enum, but the ValueCkEnumId is missing.",
                 new [] {"ckAttributeId"})
        },
        {
            "CkTypeIdUnknownTargetAttributeIdForAssociation",
             new OperationMessageTemplate(MessageLevel.Error,
                 47, "CkTypeId '{originCkTypeId}' defines for role id '{roleId}' an unknown target AttributeId '{targetCkAttributeId}' for CkType '{targetCkTypeId}'.",
                 new [] {"originCkTypeId", "roleId", "targetCkAttributeId", "targetCkTypeId"})
        },
        {
            "CkTypeIdAssociationRoleIdUnknown",
             new OperationMessageTemplate(MessageLevel.Error,
                 48, "CkTypeId '{ckTypeId}' defines AssociationRoleId '{ckAssociationId}' that is unknown. This may happen because a dependency to another construction kit model is missing.",
                 new [] {"ckTypeId", "ckAssociationId"})
        },
        {
            "CkAssociationRoleAttributeNameNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 49, "CkAssociationRole '{ckAssociationRole}' defines attribute name '{attributeName}' that violates the unique attribute name constraint.",
                 new [] {"ckAssociationRole", "attributeName"})
        },
        {
            "CkAssociationRoleAttributeIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 50, "CkAssociationRole '{ckAssociationRole}' defines AttributeIds '{ckAttributeId}' that violates the unique attribute id constraint.",
                 new [] {"ckAssociationRole", "ckAttributeId"})
        },
        {
            "CkAttributeIdNotFoundAtType",
             new OperationMessageTemplate(MessageLevel.Error,
                 51, "CkAttributeId '{ckAttributeId}' defined at type '{ckTypeId}' not found.",
                 new [] {"ckAttributeId", "ckTypeId"})
        },
        {
            "CkAttributeIdNotFoundAtRecord",
             new OperationMessageTemplate(MessageLevel.Error,
                 52, "CkAttributeId '{ckAttributeId}' defined at record '{ckRecordId}' not found.",
                 new [] {"ckAttributeId", "ckRecordId"})
        },
        {
            "FileContainsNoModel",
             new OperationMessageTemplate(MessageLevel.Warning,
                 53, "File does not contain a model. It will be ignored.",
                 new string[] {})
        },
        {
            "NoImportsFound",
             new OperationMessageTemplate(MessageLevel.Warning,
                 54, "No imports founds in construction kit model configuration file.",
                 new string[] {})
        },
        {
            "EnumIsNotExtensibleButContainsExtension",
             new OperationMessageTemplate(MessageLevel.Error,
                 55, "Enum '{ckEnumId}' is not extensible but contains an extension.",
                 new [] {"ckEnumId"})
        },
        {
            "EnumNameMayNotContainWhitespaceSpecialCharacters",
             new OperationMessageTemplate(MessageLevel.Error,
                 56, "Enum '{ckEnumId}', key '{CKEnumKey}' name may not contain whitespace or special characters.",
                 new [] {"ckEnumId", "CKEnumKey"})
        },
        {
            "EnumNameMyNotBeEmpty",
             new OperationMessageTemplate(MessageLevel.Error,
                 57, "Enum '{ckEnumId}', key '{CKEnumKey}' name may not contain whitespace or special characters.",
                 new [] {"ckEnumId", "CKEnumKey"})
        },
        {
            "EnumKeyMayNotBeNegative",
             new OperationMessageTemplate(MessageLevel.Error,
                 58, "Enum '{ckEnumId}', key '{CKEnumKey}' cannot be negative.",
                 new [] {"ckEnumId", "CKEnumKey"})
        },
        {
            "AttributeUsesUnknownCkEnumId",
             new OperationMessageTemplate(MessageLevel.Error,
                 59, "CkAttributeId '{ckAttributeId}' uses unknown CkEnumId '{ckEnumId}'. This may happen because a dependency to another construction kit model is missing.",
                 new [] {"ckAttributeId", "ckEnumId"})
        },
        {
            "AttributeIsEnumButValueIsNotSet",
             new OperationMessageTemplate(MessageLevel.Error,
                 60, "CkAttributeId '{ckAttributeId}' defines an enum but the enum reference (ValueCkEnumId) is not set.",
                 new [] {"ckAttributeId"})
        },
        {
            "AttributeIsRecordButValueIsNotSet",
             new OperationMessageTemplate(MessageLevel.Error,
                 61, "CkAttributeId '{ckAttributeId}' defines an record or record array but the record reference (ValueCkRecordId) is not set.",
                 new [] {"ckAttributeId"})
        },
        {
            "VariableUnknown",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 62, "Variable '{variableName}' is undefined.",
                 new [] {"variableName"})
        },
        {
            "MigrationMetaParseError",
             new OperationMessageTemplate(MessageLevel.Warning,
                 63, "Failed to parse migration meta file: {errorMessage}",
                 new [] {"errorMessage"})
        },
        {
            "MigrationScriptNotFound",
             new OperationMessageTemplate(MessageLevel.Error,
                 64, "Migration script file not found.",
                 new string[] {})
        },
        {
            "MigrationScriptParseError",
             new OperationMessageTemplate(MessageLevel.Error,
                 65, "Failed to parse migration script file: {errorMessage}",
                 new [] {"errorMessage"})
        },
        {
            "MultipleVersionsOfCkModelResolved",
             new OperationMessageTemplate(MessageLevel.FatalError,
                 66, "Multiple versions of construction kit model '{modelName}' were resolved as transitive dependencies: {versions}. Conflicting versions are referenced by: {origins}. This typically happens when different catalogs (LocalFileSystem, public/private GitHub) hold dependents that pin different versions of the same model. Resolutions: rebuild the conflicting dependents against a single common version, narrow the dependency range in the consumer's ckModel.yaml, or disable catalogs that hold stale entries (MSBuild properties OctoPublicGitHubCatalogIsEnabled / OctoPrivateGitHubCatalogIsEnabled).",
                 new [] {"modelName", "versions", "origins"})
        },
        {
            "DisplayRuleSyntaxInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 67, "Display rule '{ruleProperty}' of type '{ckTypeId}' is invalid: {errorMessage}",
                 new [] {"ruleProperty", "ckTypeId", "errorMessage"})
        },
        {
            "DisplayRuleAttributePathUnknown",
             new OperationMessageTemplate(MessageLevel.Error,
                 68, "Display rule '{ruleProperty}' of type '{ckTypeId}' references unknown attribute path '{attributePath}'. Only own attributes (including record paths) can be referenced; associations are not supported.",
                 new [] {"ruleProperty", "ckTypeId", "attributePath"})
        },
        {
            "OwnerAttributeInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 69, "Owner attribute '{ownerAttributePath}' of type '{ckTypeId}' is invalid: {reason}",
                 new [] {"ckTypeId", "ownerAttributePath", "reason"})
        },
        {
            "SecretAttributeHasDefaultValues",
             new OperationMessageTemplate(MessageLevel.Error,
                 70, "Secret attribute '{ckAttributeId}' declares defaultValues. A Secret attribute cannot have default values - a credential must never ship with the model; set it after installation.",
                 new [] {"ckAttributeId"})
        },
        {
            "SecretAttributeAssignmentInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 71, "Secret attribute '{attributeName}' ('{ckAttributeId}') of '{ckElementId}' is invalid: {reason}",
                 new [] {"ckElementId", "attributeName", "ckAttributeId", "reason"})
        },
        {
            "SecretAttributeOwnershipNotSecret",
             new OperationMessageTemplate(MessageLevel.Error,
                 72, "Secret attribute '{attributeName}' of '{ckElementId}' declares ownership '{ownership}'. The effective ownership of a Secret attribute is always 'Secret'; remove the override or declare 'ownership: Secret'.",
                 new [] {"ckElementId", "attributeName", "ownership"})
        },
        {
            "SecretAttributeIndexed",
             new OperationMessageTemplate(MessageLevel.Error,
                 73, "Index of type '{ckTypeId}' references Secret attribute path '{attributePath}'. Secret attributes cannot be indexed - the stored value is ciphertext.",
                 new [] {"ckTypeId", "attributePath"})
        },
        {
            "SecretAttributeReferencedByDisplayRule",
             new OperationMessageTemplate(MessageLevel.Error,
                 74, "Display rule '{ruleProperty}' of type '{ckTypeId}' references Secret attribute path '{attributePath}'. Display rules cannot reveal Secret attributes.",
                 new [] {"ruleProperty", "ckTypeId", "attributePath"})
        },
        {
            "SecretAttributeRequiresSystemDependency",
             new OperationMessageTemplate(MessageLevel.Error,
                 75, "Construction kit model '{modelId}' uses Secret attributes and must depend on System >= {minimumVersion} (declared: {declaredDependency}). Declare the dependency as 'System-[{minimumVersion},3.0)' so engines that do not know the Secret value type fail with a dependency error.",
                 new [] {"modelId", "minimumVersion", "declaredDependency"})
        },
        {
            "RecordWithSecretRequiresRecordKey",
             new OperationMessageTemplate(MessageLevel.Error,
                 76, "Record '{ckRecordId}' contains Secret attribute(s) {secretAttributes} but declares no 'recordKey'. A record with Secret sub-attributes must name the sub-attribute that identifies an element, so a secret left empty on a record array replace can be carried over from the stored element with the same key.",
                 new [] {"ckRecordId", "secretAttributes"})
        },
        {
            "RecordKeyInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 77, "Record key '{recordKey}' of record '{ckRecordId}' is invalid: {reason}",
                 new [] {"ckRecordId", "recordKey", "reason"})
        },
        {
            "CkLanguageFeatureRequiresV2",
             new OperationMessageTemplate(MessageLevel.Error,
                 90, "Model '{modelId}' uses the CK v2 feature '{feature}' at '{element}', which requires 'ckLanguage: 2' in ckModel.yaml (declared: {ckLanguage}).",
                 new [] {"modelId", "feature", "element", "ckLanguage"})
        },
        {
            "CkLanguageNotSupported",
             new OperationMessageTemplate(MessageLevel.Error,
                 91, "Model '{modelId}' declares ckLanguage {ckLanguage}, but this engine supports ckLanguage 1 to {maxCkLanguage}. Use an engine that supports the model's CK language version.",
                 new [] {"modelId", "ckLanguage", "maxCkLanguage"})
        },
        {
            "CkInterfaceIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 92, "Interface '{ckInterfaceId}' is defined more than once.",
                 new [] {"ckInterfaceId"})
        },
        {
            "CkInterfaceNameCollidesWithType",
             new OperationMessageTemplate(MessageLevel.Error,
                 93, "Interface '{ckInterfaceId}' has the same name as type '{ckTypeId}' of the same model. Interface and type names of a model must differ (they share the GraphQL type namespace).",
                 new [] {"ckInterfaceId", "ckTypeId"})
        },
        {
            "CkInterfaceAttributeUnknown",
             new OperationMessageTemplate(MessageLevel.Error,
                 94, "Member '{attributeName}' of interface '{ckInterfaceId}' references unknown attribute '{ckAttributeId}'. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"attributeName", "ckInterfaceId", "ckAttributeId"})
        },
        {
            "ImplementsUnknownCkInterface",
             new OperationMessageTemplate(MessageLevel.Error,
                 95, "Type '{ckTypeId}' implements unknown interface '{ckInterfaceId}'. Please check if you have set dependency to the correct construction kit model.",
                 new [] {"ckTypeId", "ckInterfaceId"})
        },
        {
            "CkInterfaceMemberMissing",
             new OperationMessageTemplate(MessageLevel.Error,
                 96, "Type '{ckTypeId}' implements '{ckInterfaceId}' but does not assign required member '{ckAttributeId}' (name '{attributeName}').",
                 new [] {"ckTypeId", "ckInterfaceId", "ckAttributeId", "attributeName"})
        },
        {
            "CkInterfaceMemberMultiplicityMismatch",
             new OperationMessageTemplate(MessageLevel.Error,
                 97, "Type '{ckTypeId}' implements '{ckInterfaceId}' but assigns required member '{ckAttributeId}' (name '{attributeName}') with 'isOptional: true'. A required interface member must be required on the implementing type.",
                 new [] {"ckTypeId", "ckInterfaceId", "ckAttributeId", "attributeName"})
        },
        {
            "CkInterfaceMemberNameMismatch",
             new OperationMessageTemplate(MessageLevel.Error,
                 98, "Type '{ckTypeId}' implements '{ckInterfaceId}' and assigns member '{ckAttributeId}' under the name '{assignedName}', expected '{attributeName}'.",
                 new [] {"ckTypeId", "ckInterfaceId", "ckAttributeId", "assignedName", "attributeName"})
        },
        {
            "CkInterfaceMemberHidden",
             new OperationMessageTemplate(MessageLevel.Error,
                 99, "Type '{ckTypeId}' implements '{ckInterfaceId}' but assigns member '{ckAttributeId}' (name '{attributeName}') with 'access: Hidden'. Interface members must be visible.",
                 new [] {"ckTypeId", "ckInterfaceId", "ckAttributeId", "attributeName"})
        },
        {
            "CkMethodIdNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 100, "Method '{methodId}' of type '{ckTypeId}' is not unique: {reason}",
                 new [] {"methodId", "ckTypeId", "reason"})
        },
        {
            "CkMethodParameterInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 101, "Method '{methodId}' of type '{ckTypeId}' is invalid: {reason}",
                 new [] {"methodId", "ckTypeId", "reason"})
        },
        {
            "CkMethodNameReserved",
             new OperationMessageTemplate(MessageLevel.Error,
                 102, "Method '{methodId}' of type '{ckTypeId}' uses the reserved name '{methodName}'. The names 'Create', 'Update' and 'Delete' are reserved for the generic mutations (case-insensitive).",
                 new [] {"methodId", "ckTypeId", "methodName"})
        },
        {
            "CkMethodErrorCodeInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 103, "Error code '{code}' of method '{methodId}' of type '{ckTypeId}' is invalid: {reason}",
                 new [] {"code", "methodId", "ckTypeId", "reason"})
        },
        {
            "CkMethodAuthorizationInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 104, "Authorization of method '{methodId}' of type '{ckTypeId}' is invalid: {reason}",
                 new [] {"methodId", "ckTypeId", "reason"})
        },
        {
            "RestrictedAttributeInDerivedRule",
             new OperationMessageTemplate(MessageLevel.Error,
                 105, "{ruleProperty} '{path}' of type '{ckTypeId}' references attribute '{attributeName}' with 'access: {access}'. Display rules, owner attribute paths and text index paths are readable through other fields (rtDisplayName, filters, search) and must not expose it.",
                 new [] {"ruleProperty", "path", "ckTypeId", "attributeName", "access"})
        },
        {
            "CkInterfaceMemberNotUnique",
             new OperationMessageTemplate(MessageLevel.Error,
                 127, "Interface '{ckInterfaceId}' declares the member {what} '{value}' more than once. Each attribute and each member name may appear only once in an interface.",
                 new [] {"ckInterfaceId", "what", "value"})
        },
        {
            "CkModelRequiresNewerEngine",
             new OperationMessageTemplate(MessageLevel.Error,
                 126, "Model '{modelId}' requires construction kit engine version {minEngineVersion} or later (minEngineVersion); this engine is version {engineVersion}. Update the service before importing the model.",
                 new [] {"modelId", "minEngineVersion", "engineVersion"})
        },
        {
            "HiddenAttributeIndexed",
             new OperationMessageTemplate(MessageLevel.Error,
                 106, "Index ({indexType}) of type '{ckTypeId}' references the Hidden attribute '{attributeName}' through path '{attributePath}'. Hidden attributes cannot be indexed: a unique index reveals values through duplicate-key errors.",
                 new [] {"indexType", "ckTypeId", "attributeName", "attributePath"})
        },
        {
            "HiddenAttributeAutoCompleteValues",
             new OperationMessageTemplate(MessageLevel.Error,
                 107, "Attribute '{attributeName}' of '{ckElementId}' is Hidden and declares 'autoCompleteValues', which publish candidate values in the construction kit model. Remove the values or the Hidden access.",
                 new [] {"attributeName", "ckElementId"})
        },
        {
            "HiddenAttributeOnAssociationRole",
             new OperationMessageTemplate(MessageLevel.Error,
                 108, "Association role '{ckRoleId}' assigns attribute '{attributeName}' with access Hidden. Association attributes have no access guard; Hidden is not supported on association roles.",
                 new [] {"ckRoleId", "attributeName"})
        },
        {
            "UnknownIndexAttributePath",
             new OperationMessageTemplate(MessageLevel.Error,
                 109, "Index ({indexType}) of type '{ckTypeId}' references the unknown attribute path '{attributePath}' (segment '{segment}'). Index paths are resolved case-insensitively by the database; in a ckLanguage 2 model every segment must name an attribute of the type or of the record it traverses.",
                 new [] {"indexType", "ckTypeId", "attributePath", "segment"})
        },
        {
            "CkReferenceToInternalElement",
             new OperationMessageTemplate(MessageLevel.Error,
                 112, "'{element}' references the internal {kind} '{referencedElement}' of another model. Internal elements (visibility: Internal) can only be referenced inside their own model.",
                 new [] {"element", "kind", "referencedElement"})
        },
        {
            "CkElementNotDerivable",
             new OperationMessageTemplate(MessageLevel.Error,
                 113, "{kind} '{element}' derives from '{baseElement}' of another model, which only its own model may derive from (derivable: Model). The base model must declare 'derivable: Any' to allow it.",
                 new [] {"kind", "element", "baseElement"})
        },
        {
            "CkInterfaceExtendsInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 118, "Interface '{ckInterfaceId}' extends '{extendedInterfaceId}': {reason}.",
                 new [] {"ckInterfaceId", "extendedInterfaceId", "reason"})
        },
        {
            "CkInterfaceMemberConflict",
             new OperationMessageTemplate(MessageLevel.Error,
                 119, "Interface '{ckInterfaceId}' has conflicting members: {reason}. Members inherited through 'extends' and own members must agree on name and attribute.",
                 new [] {"ckInterfaceId", "reason"})
        },
        {
            "CkInterfaceAssociationInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 120, "Association member '{ckRoleId}' of interface '{ckInterfaceId}' is invalid: {reason}.",
                 new [] {"ckRoleId", "ckInterfaceId", "reason"})
        },
        {
            "CkInterfaceAssociationMissing",
             new OperationMessageTemplate(MessageLevel.Error,
                 121, "Type '{ckTypeId}' implements interface '{ckInterfaceId}' but has no outbound association '{ckRoleId}' to {target}{multiplicity}. Required association members must be provided by the type or its base types.",
                 new [] {"ckTypeId", "ckInterfaceId", "ckRoleId", "target", "multiplicity"})
        },
        {
            "CkInterfaceMethodConflict",
             new OperationMessageTemplate(MessageLevel.Error,
                 122, "Type '{ckTypeId}' declares method '{methodId}', which interface '{ckInterfaceId}' declares with a different invocation contract (kind, parameters, result, errors): {difference}. A type may not redeclare an interface method with another invocation contract; descriptions, authorization and execution may differ.",
                 new [] {"ckTypeId", "methodId", "ckInterfaceId", "difference"})
        },
        {
            "CkInterfaceHasNoMembers",
             new OperationMessageTemplate(MessageLevel.Error,
                 123, "Interface '{ckInterfaceId}' declares no attribute, association or method member and extends no interface.",
                 new [] {"ckInterfaceId"})
        },
        {
            "CkInterfaceDeprecated",
             new OperationMessageTemplate(MessageLevel.Warning,
                 124, "'{element}' references the deprecated interface '{ckInterfaceId}'. It is removed in the next major version of its model; migrate to its successor.",
                 new [] {"element", "ckInterfaceId"})
        },
        {
            "UnknownTargetCkInterfaceOfAssociation",
             new OperationMessageTemplate(MessageLevel.Error,
                 128, "Association '{ckRoleId}' of type '{ckTypeId}' narrows its target to the unknown interface '{ckInterfaceId}' (targetCkInterfaceId).",
                 new [] {"ckRoleId", "ckTypeId", "ckInterfaceId"})
        },
        {
            "CkMethodGeneratedNameCollision",
             new OperationMessageTemplate(MessageLevel.Error,
                 125, "Methods '{first}' and '{second}' of model '{modelId}' produce the same generated name '{generatedName}' (constant '{generatedName}MethodId', record '{generatedName}Parameters'). Rename one of the types or methods.",
                 new [] {"first", "second", "modelId", "generatedName"})
        },
        {
            "CkElementsInWrongFolder",
             new OperationMessageTemplate(MessageLevel.Warning,
                 110, "File '{file}' declares '{key}', which is only read from files in the '{expectedFolder}/' folder. These elements are ignored; move them into '{expectedFolder}/'.",
                 new [] {"file", "key", "expectedFolder"})
        },
        {
            "InvalidCompatibilityAcknowledge",
             new OperationMessageTemplate(MessageLevel.Error,
                 130, "Entry {index} of 'compatibility.acknowledge' in the ckModel.yaml of model '{modelId}' is invalid: {reason}",
                 new [] {"modelId", "index", "reason"})
        },
        {
            "CkInconsistentVisibility",
             new OperationMessageTemplate(MessageLevel.Error,
                 129, "'{element}' {reason}. (visibility consistency, ckLanguage 2: public elements reference only public elements of their model; public interface methods stay public)",
                 new [] {"element", "reason"})
        },
        {
            "CkMethodHandlerInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 131, "Method '{methodId}' of '{ckTypeId}' declares an invalid 'execution.handler': {reason}",
                 new [] {"methodId", "ckTypeId", "reason"})
        },
        {
            "CkMethodPipelineSensitiveParameter",
             new OperationMessageTemplate(MessageLevel.Error,
                 132, "Method '{methodId}' of '{ckTypeId}' declares 'execution.handler: pipeline' but has sensitive parameter(s) {parameters}: a pipeline execution stores its input, so a method with a sensitive parameter must use 'execution.handler: service'",
                 new [] {"methodId", "ckTypeId", "parameters"})
        },
        {
            "CkMethodReplacesGenericCreateInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 133, "Method '{methodId}' of '{ckTypeId}' declares an invalid 'replacesGenericCreate' ({reason}): {explanation}",
                 new [] {"methodId", "ckTypeId", "reason", "explanation"})
        },
        {
            "CkMethodPipelineSensitiveResult",
             new OperationMessageTemplate(MessageLevel.Error,
                 134, "Method '{methodId}' of '{ckTypeId}' declares 'execution.handler: pipeline' but its result is sensitive: a pipeline execution stores its output, so a method with a sensitive result must use 'execution.handler: service'",
                 new [] {"methodId", "ckTypeId"})
        },
        {
            "CkMethodDataAccessInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 135, "Method '{methodId}' of '{ckTypeId}' declares an invalid 'authorization.dataAccess': {reason}",
                 new [] {"methodId", "ckTypeId", "reason"})
        },
        {
            "BlueprintSeedCreateReplacedByMethod",
             new OperationMessageTemplate(MessageLevel.Error,
                 136, "Blueprint apply refused: the new entity '{rtId}' of type '{ckTypeId}' cannot be created from seed data because method '{methodId}' replaces the generic create (reason {reason})",
                 new [] {"rtId", "ckTypeId", "methodId", "reason"})
        },
        {
            "ImportRtCreateReplacedByMethod",
             new OperationMessageTemplate(MessageLevel.Error,
                 137, "Import refused: the new entity '{rtId}' of type '{ckTypeId}' cannot be created by an import because method '{methodId}' replaces the generic create (reason {reason})",
                 new [] {"rtId", "ckTypeId", "methodId", "reason"})
        },
        {
            "ExportedRecordDropsRequiredMember",
             new OperationMessageTemplate(MessageLevel.Warning,
                 138, "Attribute '{attributeName}' of '{ckElementId}' is exported, but the required member '{memberPath}' of record '{ckRecordId}' has ownership {memberOwnership} and is dropped from the export, so an exported record cannot be imported again. Give the member SeedOwned or TenantOwned ownership (definition or record attribute override), make it optional, give it a default value, or make the record-valued attribute RuntimeState as a whole",
                 new [] {"ckElementId", "attributeName", "ckRecordId", "memberPath", "memberOwnership"})
        },
        {
            "RtAttributeWriteRestricted",
             new OperationMessageTemplate(MessageLevel.Error,
                 139, "Write refused: the entity '{rtId}' of type '{ckTypeId}' sets attribute '{attributePath}', which only a CK method may write (access Hidden or MethodOnly); an import, blueprint seed, blueprint update or migration step cannot set it",
                 new [] {"rtId", "ckTypeId", "attributePath"})
        },
        {
            "RtIdentityOwnedWriteRestricted",
             new OperationMessageTemplate(MessageLevel.Error,
                 140, "Write refused: the entity '{rtId}' of type '{ckTypeId}' sets '{path}', which only the identity service writes (identity REST API or identity methods); a user-initiated import cannot set it",
                 new [] {"rtId", "ckTypeId", "path"})
        },
        {
            "RtRecordMemberNotPreservable",
             new OperationMessageTemplate(MessageLevel.Error,
                 141, "Import refused: the entity '{rtId}' of type '{ckTypeId}' writes a record array without a usable record key, and a stored element holds a value in '{path}', which only a CK method may write (access Hidden or MethodOnly); the elements cannot be matched, so the value would be lost. Declare a recordKey the caller may write, or leave the record array out",
                 new [] {"rtId", "ckTypeId", "path"})
        },
        {
            "CkMethodModeInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 142, "Method '{methodId}' of '{ckTypeId}' declares an invalid 'execution.mode': {reason}",
                 new [] {"methodId", "ckTypeId", "reason"})
        },
        {
            "CkTypeWriteAccessInvalid",
             new OperationMessageTemplate(MessageLevel.Error,
                 143, "Type '{ckTypeId}' declares an invalid 'writeAccess': {reason}",
                 new [] {"ckTypeId", "reason"})
        },
        {
            "RtTypeWriteAccessDenied",
             new OperationMessageTemplate(MessageLevel.Error,
                 144, "Write refused: the {operation} of entity '{rtId}' of type '{ckTypeId}' is restricted by the 'writeAccess' of type '{restrictingCkTypeId}'. The caller is principal '{principalKind}' on channel '{channel}'; only the principals [{principals}] or the channels [{channels}] may write it",
                 new [] {"operation", "rtId", "ckTypeId", "restrictingCkTypeId", "principalKind", "channel", "principals", "channels"})
        },
        {
            "CkModelSystemReferenceMismatch",
             new OperationMessageTemplate(MessageLevel.Error,
                 145, "Model '{modelId}' was compiled against '{referencedModelId}' but '{installedModelId}' is installed. The model needs to be recompiled against the current system version.",
                 new [] {"modelId", "referencedModelId", "installedModelId"})
        },
        {
            "CkModelDependencyNotResolvable",
             new OperationMessageTemplate(MessageLevel.Error,
                 146, "The dependencies of model '{modelId}' cannot be resolved against the installed models: {detail}",
                 new [] {"modelId", "detail"})
        },
        {
            "CkModelDraftUnreadable",
             new OperationMessageTemplate(MessageLevel.Error,
                 147, "The CK model draft cannot be read: {detail}",
                 new [] {"detail"})
        },
        {
            "CkModelInlineDraftTooLarge",
             new OperationMessageTemplate(MessageLevel.Error,
                 148, "The inline CK model draft is too large: {detail}",
                 new [] {"detail"})
        },
        {
            "BlueprintManifestMissing",
             new OperationMessageTemplate(MessageLevel.Error,
                 149, "Blueprint metadata file not found: {fileName}",
                 new string[] {"fileName"})
        },
        {
            "BlueprintManifestUnreadable",
             new OperationMessageTemplate(MessageLevel.Error,
                 150, "The blueprint metadata file cannot be read: {detail}",
                 new string[] {"detail"})
        },
        {
            "BlueprintIdMissing",
             new OperationMessageTemplate(MessageLevel.Error,
                 151, "Blueprint ID is required",
                 new string[] {})
        },
        {
            "BlueprintSeedDataFileMissing",
             new OperationMessageTemplate(MessageLevel.Warning,
                 152, "Seed data file not found: {seedDataPath}",
                 new string[] {"seedDataPath"})
        },
        {
            "BlueprintSeedDataFileOfSeveralMissing",
             new OperationMessageTemplate(MessageLevel.Error,
                 153, "Seed data file not found: {seedDataPath}",
                 new string[] {"seedDataPath"})
        },
        {
            "BlueprintSeedDataPathAndPathsDeclared",
             new OperationMessageTemplate(MessageLevel.Warning,
                 154, "Blueprint declares both 'seedDataPath' and 'seedDataPaths'. Both are loaded ('seedDataPath' first), but listing every file in 'seedDataPaths' keeps the seed in one place.",
                 new string[] {})
        },
        {
            "BlueprintSeedDataFileUnparsable",
             new OperationMessageTemplate(MessageLevel.Error,
                 155, "Seed data file could not be parsed: {detail}",
                 new string[] {"detail"})
        },
        {
            "BlueprintSeedEntityDuplicateInFile",
             new OperationMessageTemplate(MessageLevel.Warning,
                 156, "Duplicate entity '{identity}' in the same seed data file",
                 new string[] {"identity"})
        },
        {
            "BlueprintSeedEntityDuplicateAcrossFiles",
             new OperationMessageTemplate(MessageLevel.Error,
                 157, "Duplicate entity '{identity}' — already declared in '{declaredIn}'",
                 new string[] {"identity", "declaredIn"})
        },
        {
            "BlueprintSeedDataFileUnreferenced",
             new OperationMessageTemplate(MessageLevel.Warning,
                 158, "Seed data file '{seedDataPath}' is not referenced by 'seedDataPath' / 'seedDataPaths' and will not be imported",
                 new string[] {"seedDataPath"})
        },
        {
            "BlueprintSeedRtIdReusedAcrossTypes",
             new OperationMessageTemplate(MessageLevel.Warning,
                 159, "rtId '{rtId}' is used by '{identity}' and by '{otherIdentity}'. That is legal (entities are keyed by CK type plus rtId) but makes association targets easy to get wrong - prefer a distinct id per entity.",
                 new string[] {"rtId", "identity", "otherIdentity"})
        },
        {
            "BlueprintSeedSecretValue",
             new OperationMessageTemplate(MessageLevel.Error,
                 160, "Seed entity '{identity}' sets Secret attribute '{attributeId}' to a value. Seeds may only leave Secret attributes empty or omit them; placeholders such as '<...>' or 'TODO_SET_<NAME>' are values and not allowed either. Set the secret after installation (Studio, octo-cli) and rotate any credential that was committed.",
                 new string[] {"identity", "attributeId"})
        },
        {
            "BlueprintSecretLintModelUnresolved",
             new OperationMessageTemplate(MessageLevel.Warning,
                 161, "Secret seed lint: CK model '{modelId}' could not be resolved from any catalog; seed values of its attributes are not checked.",
                 new string[] {"modelId"})
        },
        {
            "BlueprintCkModelDependencyNameMissing",
             new OperationMessageTemplate(MessageLevel.Error,
                 162, "CK model dependency name is required",
                 new string[] {})
        },
        {
            "BlueprintCkModelDependencyNotInCatalogs",
             new OperationMessageTemplate(MessageLevel.Error,
                 163, "CK model dependency '{modelId}' in range '{versionRange}' resolves in none of the CK model catalogs ({catalogs})",
                 new string[] {"modelId", "versionRange", "catalogs"})
        },
        {
            "BlueprintCkModelDependencyNoMinimumVersion",
             new OperationMessageTemplate(MessageLevel.Error,
                 164, "CK model dependency '{modelId}' has no minimum version in range '{versionRange}'",
                 new string[] {"modelId", "versionRange"})
        },
        {
            "BlueprintCkModelDependenciesNotChecked",
             new OperationMessageTemplate(MessageLevel.Info,
                 165, "The CK model dependency ranges were not checked against CK model catalogs: {reason}",
                 new string[] {"reason"})
        },
        {
            "BlueprintCkModelDependencyNotCheckable",
             new OperationMessageTemplate(MessageLevel.Warning,
                 166, "CK model dependency '{modelId}' in range '{versionRange}' could not be checked: {reason}",
                 new string[] {"modelId", "versionRange", "reason"})
        },
        {
            "BlueprintDraftUnreadable",
             new OperationMessageTemplate(MessageLevel.Error,
                 167, "The blueprint draft cannot be read: {detail}",
                 new string[] {"detail"})
        },
        {
            "RtReleasedDocumentLocked",
             new OperationMessageTemplate(MessageLevel.Error,
                 168, "Write refused: entity '{rtId}' of type '{ckTypeId}' is a released document (state '{state}' of number range '{numberRange}'); the {operation} would change {changes}. A released document is never changed or deleted; only the attributes [{changeableAttributes}] may still change",
                 new string[] {"rtId", "ckTypeId", "state", "numberRange", "operation", "changes", "changeableAttributes"})
        },
        {
            "RtStornoOfUnreleasedDocument",
             new OperationMessageTemplate(MessageLevel.Error,
                 169, "Storno refused: '{stornoRtId}' of type '{stornoCkTypeId}' cancels '{originalRtId}' of type '{originalCkTypeId}', which is not a released document; a draft is edited or deleted instead",
                 new string[] {"stornoRtId", "stornoCkTypeId", "originalRtId", "originalCkTypeId"})
        },
        {
            "RtStornoOriginalAlreadyCancelled",
             new OperationMessageTemplate(MessageLevel.Error,
                 170, "Storno refused: '{originalRtId}' of type '{originalCkTypeId}' is already cancelled by the released storno '{existingStornoRtId}'; '{stornoRtId}' would be a second storno",
                 new string[] {"originalRtId", "originalCkTypeId", "existingStornoRtId", "stornoRtId"})
        },
        {
            "RtStornoOfStorno",
             new OperationMessageTemplate(MessageLevel.Error,
                 171, "Storno refused: '{originalRtId}' of type '{originalCkTypeId}' is itself a storno; '{stornoRtId}' cannot cancel it, a correction of the correction is a new document",
                 new string[] {"originalRtId", "originalCkTypeId", "stornoRtId"})
        },
        {
            "RtStornoTypeNotConfigured",
             new OperationMessageTemplate(MessageLevel.Error,
                 172, "Storno refused: '{stornoRtId}' of type '{stornoCkTypeId}' cannot cancel '{originalRtId}' of type '{originalCkTypeId}': the number range of the original configures the storno type '{configuredStornoCkTypeId}'",
                 new string[] {"stornoRtId", "stornoCkTypeId", "originalRtId", "originalCkTypeId", "configuredStornoCkTypeId"})
        },
        {
            "RtDocumentAuditEntryAppendOnly",
             new OperationMessageTemplate(MessageLevel.Error,
                 173, "Write refused: '{rtId}' of type '{ckTypeId}' is an entry of the document audit trail; the {operation} is refused, audit entries are append-only",
                 new string[] {"rtId", "ckTypeId", "operation"})
        },
        {
            "RtReleasedDocumentNumberSupplied",
             new OperationMessageTemplate(MessageLevel.Error,
                 174, "Write refused: the {operation} of '{rtId}' of type '{ckTypeId}' supplies '{value}' for the number attribute '{attributeName}'; number range '{numberRange}' numbers its documents on release, so the number is never supplied by the caller",
                 new string[] {"operation", "rtId", "ckTypeId", "value", "attributeName", "numberRange"})
        },
        {
            "BlueprintSeedIdentityEdgeTargetMissing",
             new OperationMessageTemplate(MessageLevel.Error,
                 175, "Blueprint apply refused: the identity association '{roleId}' from '{origin}' points at '{target}', which exists neither in the seed nor in the tenant; an identity edge is never skipped or deferred. Install what brings the target first (roles of System.Identity.Bootstrap exist once the identity service has set the tenant up)",
                 new string[] {"roleId", "origin", "target"})
        },
        {
            "CkModelDraftDeclaresNoElements",
             new OperationMessageTemplate(MessageLevel.Error,
                 176, "The CK model draft '{modelId}' declares no type, record, enum or interface, so it would import an empty model: {detail}",
                 new string[] {"modelId", "detail"})
        },
        {
            "CkModelDraftFileNotRead",
             new OperationMessageTemplate(MessageLevel.Error,
                 177, "The file '{file}' of the CK model draft is not read by the compiler: {detail}",
                 new string[] {"file", "detail"})
        },
        {
            "RtDefaultWriteDenied",
             new OperationMessageTemplate(MessageLevel.Error,
                 178, "Write refused: the {operation} of entity '{rtId}' of type '{ckTypeId}' needs a role that may write it. No enforced data policy governs the type and the write came through no 'writeAccess' channel (a principal kind alone does not admit it), so only the roles [{writerRoles}] may write it; the caller (principal '{principalKind}') holds [{roles}]",
                 new string[] {"operation", "rtId", "ckTypeId", "writerRoles", "principalKind", "roles"})
        },
        {
            "RtTypeWriterRoleDenied",
             new OperationMessageTemplate(MessageLevel.Error,
                 179, "Write refused: the {operation} of entity '{rtId}' of type '{ckTypeId}' needs one of the roles [{writerRoles}], the writer set the host configures for this type (DataPermissions:DefaultWriters:RolesByType); the caller (principal '{principalKind}') holds [{roles}]",
                 new string[] {"operation", "rtId", "ckTypeId", "writerRoles", "principalKind", "roles"})
        },
        {
            "YamlDocumentRefused",
             new OperationMessageTemplate(MessageLevel.Error,
                 180, "The YAML document is refused: {detail}",
                 new string[] {"detail"})
        },
        {
            "MigrationScriptPathNotAllowed",
             new OperationMessageTemplate(MessageLevel.Error,
                 185, "The migration script path '{scriptPath}' is not allowed. Use a path inside the migrations folder of at most 1024 characters, without '..', drive or link.",
                 new string[] {"scriptPath"})
        },
        {
            "MigrationScriptPathsOmitted",
             new OperationMessageTemplate(MessageLevel.Error,
                 188, "{omitted} more script reference(s) of this file are not allowed or name a missing file, and are not listed. Fix the listed ones and compile again.",
                 new string[] {"omitted"})
        },
    };
}

