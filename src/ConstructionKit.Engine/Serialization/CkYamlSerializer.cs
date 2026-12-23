using System.Text;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Meshmakers.Octo.ConstructionKit.Engine.Serialization;

/// <summary>
///     Implements a serializer for the CK model in YAML format.
/// </summary>
/// <remarks>
///     Currently there is no YAML serializer that supports JSON schema validation
///     out of the box. Therefore we use the YamlDotNet library and implement the validation
///     using the <see cref="ICkSchemaValidator" /> interface. That results that the stream
///     is used twice: for validation and for deserialization. This is not optimal.
/// </remarks>
internal class CkYamlSerializer : ICkYamlSerializer
{
    private readonly ICkSchemaValidator _ckSchemaValidator;
    private readonly IDeserializer _deserializer;
    private readonly ISerializer _serializer;

    // ReSharper disable once ConvertConstructorToMemberInitializers
    /// <summary>
    ///     Creates a new instance of the <see cref="CkYamlSerializer" /> class.
    /// </summary>
    /// <param name="ckSchemaValidator"></param>
    public CkYamlSerializer(ICkSchemaValidator ckSchemaValidator)
    {
        _ckSchemaValidator = ckSchemaValidator;

        _serializer = new SerializerBuilder()
            // AB#10363: LF on every platform, so a Windows-built compiled model is byte-identical to a Linux-built one.
            .WithNewLine("\n")
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithTypeConverter(new CkModelIdConverter())
            .WithTypeConverter(new CkModelIdVersionRangeConverter())
            .WithTypeConverter(new CkTypeIdConverter())
            .WithTypeConverter(new CkRecordIdConverter())
            .WithTypeConverter(new CkEnumIdConverter())
            .WithTypeConverter(new CkAttributeIdConverter())
            .WithTypeConverter(new CkAssociationRoleIdConverter())
            .WithTypeConverter(new CkInterfaceIdConverter())

            .WithTypeConverter(new CkIdAttributeIdConverter())
            .WithTypeConverter(new CkIdTypeIdConverter())
            .WithTypeConverter(new CkIdRecordIdConverter())
            .WithTypeConverter(new CkIdEnumIdConverter())
            .WithTypeConverter(new CkIdAssociationRoleIdConverter())
            .WithTypeConverter(new CkIdInterfaceIdConverter())

            .WithTypeConverter(new RtCkIdAttributeIdConverter())
            .WithTypeConverter(new RtCkIdTypeIdConverter())
            .WithTypeConverter(new RtCkIdRecordIdConverter())
            .WithTypeConverter(new RtCkIdEnumIdConverter())
            .WithTypeConverter(new RtCkIdAssociationRoleIdConverter())
            .WithTypeConverter(new RtCkIdInterfaceIdConverter())
            .WithEventEmitter(next => new MultilineScalarStyleEmitter(next))
            .Build();
        _deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithTypeConverter(new CkModelIdConverter())
            .WithTypeConverter(new CkModelIdVersionRangeConverter())
            .WithTypeConverter(new CkTypeIdConverter())
            .WithTypeConverter(new CkRecordIdConverter())
            .WithTypeConverter(new CkEnumIdConverter())
            .WithTypeConverter(new CkAttributeIdConverter())
            .WithTypeConverter(new CkAssociationRoleIdConverter())
            .WithTypeConverter(new CkInterfaceIdConverter())

            .WithTypeConverter(new CkIdAttributeIdConverter())
            .WithTypeConverter(new CkIdTypeIdConverter())
            .WithTypeConverter(new CkIdRecordIdConverter())
            .WithTypeConverter(new CkIdEnumIdConverter())
            .WithTypeConverter(new CkIdAssociationRoleIdConverter())
            .WithTypeConverter(new CkIdInterfaceIdConverter())

            .WithTypeConverter(new RtCkIdAttributeIdConverter())
            .WithTypeConverter(new RtCkIdTypeIdConverter())
            .WithTypeConverter(new RtCkIdRecordIdConverter())
            .WithTypeConverter(new RtCkIdEnumIdConverter())
            .WithTypeConverter(new RtCkIdAssociationRoleIdConverter())
            .WithTypeConverter(new RtCkIdInterfaceIdConverter())
            .IgnoreUnmatchedProperties() // set because $schema is not in the model and we don't want to fail on it
            .Build();
    }

    /// <inheritdoc />
    public Task SerializeAsync(StreamWriter streamWriter, CkModelConfigDto modelConfig)
    {
        _serializer.Serialize(streamWriter, modelConfig);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SerializeAsync(StreamWriter streamWriter, CkCompiledModelRoot compiledModel)
    {
        _serializer.Serialize(streamWriter, compiledModel);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SerializeAsync(StreamWriter streamWriter, CkMetaRootDto metaRootDto)
    {
        _serializer.Serialize(streamWriter, metaRootDto);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SerializeAsync(StreamWriter streamWriter, CkElementsRootDto elementsRootDto)
    {
        _serializer.Serialize(streamWriter, elementsRootDto);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<CkModelConfigDto> DeserializeModelConfigAsync(Stream stream, string locationReference, OperationResult operationResult)
    {
        _ckSchemaValidator.ValidateModelConfigInYaml(stream, locationReference, operationResult);
        if (operationResult.HasErrors)
        {
            throw ModelParseException.SchemaValidationFailed(locationReference, operationResult);
        }

        using var streamReader = new StreamReader(stream);
        var yaml = streamReader.ReadToEnd();
        YamlDocumentGuard.EnsureWithinLimits(yaml);
        var modelConfigDto = _deserializer.Deserialize<CkModelConfigDto>(yaml);
        return Task.FromResult(modelConfigDto ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult));
    }

    /// <inheritdoc />
    public Task<CkMetaRootDto> DeserializeMetaAsync(Stream stream, string locationReference, OperationResult operationResult)
    {
        _ckSchemaValidator.ValidateMetaInYaml(stream, locationReference, operationResult);
        if (operationResult.HasErrors)
        {
            throw ModelParseException.SchemaValidationFailed(locationReference, operationResult);
        }

        using var streamReader = new StreamReader(stream);
        var yaml = streamReader.ReadToEnd();
        YamlDocumentGuard.EnsureWithinLimits(yaml);
        var ckMetaDto = _deserializer.Deserialize<CkMetaRootDto>(yaml);
        return Task.FromResult(ckMetaDto ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult));
    }

    /// <inheritdoc />
    public Task<CkElementsRootDto> DeserializeElementsAsync(Stream stream, string locationReference, OperationResult operationResult)
    {
        _ckSchemaValidator.ValidateElementsInYaml(stream, locationReference, operationResult);
        if (operationResult.HasErrors)
        {
            throw ModelParseException.SchemaValidationFailed(locationReference, operationResult);
        }

        using var streamReader = new StreamReader(stream);
        var yaml = streamReader.ReadToEnd();
        YamlDocumentGuard.EnsureWithinLimits(yaml);
        var ckElementsDto = _deserializer.Deserialize<CkElementsRootDto>(yaml);
        return Task.FromResult(ckElementsDto ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult));
    }

    /// <inheritdoc />
    public Task<CkCompiledModelRoot> DeserializeCompiledModelRootAsync(string s, string locationReference,
        OperationResult operationResult)
        => DeserializeCompiledModelRootAsync(s, locationReference, operationResult, tolerantToUnknownProperties: false);

    /// <inheritdoc />
    public async Task<CkCompiledModelRoot> DeserializeCompiledModelRootAsync(string s, string locationReference,
        OperationResult operationResult, bool tolerantToUnknownProperties)
    {
        var byteArray = Encoding.UTF8.GetBytes(s);
        using var memStream = new MemoryStream(byteArray);
        var ckCompiledModelRoot = await DeserializeCompiledModelRootAsync(memStream, locationReference, operationResult, tolerantToUnknownProperties).ConfigureAwait(false);
        return ckCompiledModelRoot ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult);
    }

    /// <inheritdoc />
    public CkCompiledModelRoot DeserializeCompiledModelRoot(string s, string locationReference, OperationResult operationResult)
        => DeserializeCompiledModelRoot(s, locationReference, operationResult, tolerantToUnknownProperties: false);

    /// <inheritdoc />
    public CkCompiledModelRoot DeserializeCompiledModelRoot(string s, string locationReference,
        OperationResult operationResult, bool tolerantToUnknownProperties)
    {
        var byteArray = Encoding.UTF8.GetBytes(s);
        using var memStream = new MemoryStream(byteArray);
        var ckCompiledModelRoot =  DeserializeCompiledModelRoot(memStream, locationReference, operationResult, tolerantToUnknownProperties);
        return ckCompiledModelRoot ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult);
    }

    /// <inheritdoc />
    public Task<CkCompiledModelRoot> DeserializeCompiledModelRootAsync(Stream stream, string locationReference,
        OperationResult operationResult)
        => DeserializeCompiledModelRootAsync(stream, locationReference, operationResult, tolerantToUnknownProperties: false);

    /// <inheritdoc />
    public Task<CkCompiledModelRoot> DeserializeCompiledModelRootAsync(Stream stream, string locationReference,
        OperationResult operationResult, bool tolerantToUnknownProperties)
    {
        return Task.FromResult(DeserializeCompiledModelRoot(stream, locationReference, operationResult, tolerantToUnknownProperties));
    }

    private CkCompiledModelRoot DeserializeCompiledModelRoot(Stream stream, string locationReference,
        OperationResult operationResult, bool tolerantToUnknownProperties = false)
    {
        _ckSchemaValidator.ValidateCompiledModelInYaml(stream, locationReference, operationResult, tolerantToUnknownProperties);
        if (operationResult.HasErrors)
        {
            throw ModelParseException.SchemaValidationFailed(locationReference, operationResult);
        }

        using var streamReader = new StreamReader(stream);
        var yaml = streamReader.ReadToEnd();
        YamlDocumentGuard.EnsureWithinLimits(yaml);
        var ckModelRoot = _deserializer.Deserialize<CkCompiledModelRoot>(yaml);
        return ckModelRoot ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult);
    }
}