using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Json.Schema;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Engine.Messages;

namespace Meshmakers.Octo.ConstructionKit.Engine.Serialization;

/// <summary>
///     Implements a serializer for the CK model in JSON format.
/// </summary>
internal class CkJsonSerializer : ICkJsonSerializer
{
    private const string Validation = "validation";
    private readonly JsonSerializerOptions _options;
    private readonly JsonSerializerOptions _tolerantOptions;

    // ReSharper disable once ConvertConstructorToMemberInitializers
    /// <summary>
    ///     Creates a new instance of the <see cref="CkJsonSerializer" /> class.
    /// </summary>
    public CkJsonSerializer()
    {
        _options = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            // AB#10363: LF on every platform, so a Windows-built catalog JSON is byte-identical to a Linux-built one.
            NewLine = "\n",
            Converters =
            {
                new OctoValidatingJsonConverterFactory { RequireFormatValidation = true, OutputFormat = OutputFormat.List }
            }
        };
        _tolerantOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            // AB#10363: LF on every platform, so a Windows-built catalog JSON is byte-identical to a Linux-built one.
            NewLine = "\n",
            Converters =
            {
                new OctoValidatingJsonConverterFactory
                {
                    RequireFormatValidation = true,
                    OutputFormat = OutputFormat.List,
                    IgnoreAdditionalProperties = true
                }
            }
        };
    }

    /// <inheritdoc />
    public async Task SerializeAsync(StreamWriter streamWriter, CkModelConfigDto modelConfig)
    {
        await JsonSerializer.SerializeAsync(streamWriter.BaseStream, modelConfig, _options).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SerializeAsync(StreamWriter streamWriter, CkCompiledModelRoot compiledModel)
    {
        await JsonSerializer.SerializeAsync(streamWriter.BaseStream, compiledModel, _options).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SerializeAsync(StreamWriter streamWriter, CkMetaRootDto metaRootDto)
    {
        await JsonSerializer.SerializeAsync(streamWriter.BaseStream, metaRootDto, _options).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SerializeAsync(StreamWriter streamWriter, CkElementsRootDto elementsRootDto)
    {
        await JsonSerializer.SerializeAsync(streamWriter.BaseStream, elementsRootDto, _options).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CkModelConfigDto> DeserializeModelConfigAsync(Stream stream, string locationReference, OperationResult operationResult)
    {
        try
        {
            var ckMetaDto = await JsonSerializer.DeserializeAsync<CkModelConfigDto>(stream, _options).ConfigureAwait(false);
            return ckMetaDto ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult);
        }
        catch (JsonException e)
        {
            CheckException(locationReference, operationResult, e);
            throw ModelParseException.CannotDeserializeModel(locationReference, operationResult, e);
        }
    }

    /// <inheritdoc />
    public async Task<CkMetaRootDto> DeserializeMetaAsync(Stream stream, string locationReference, OperationResult operationResult)
    {
        try
        {
            var ckMetaDto = await JsonSerializer.DeserializeAsync<CkMetaRootDto>(stream, _options).ConfigureAwait(false);
            return ckMetaDto ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult);
        }
        catch (JsonException e)
        {
            CheckException(locationReference, operationResult, e);
            throw ModelParseException.CannotDeserializeModel(locationReference, operationResult, e);
        }
    }

    /// <inheritdoc />
    public async Task<CkElementsRootDto> DeserializeElementsAsync(Stream stream, string locationReference, OperationResult operationResult)
    {
        try
        {
            var ckElementsDto = await JsonSerializer.DeserializeAsync<CkElementsRootDto>(stream, _options).ConfigureAwait(false);
            return ckElementsDto ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult);
        }
        catch (JsonException e)
        {
            CheckException(locationReference, operationResult, e);
            throw ModelParseException.CannotDeserializeModel(locationReference, operationResult, e);
        }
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
        return await DeserializeCompiledModelRootAsync(memStream, locationReference, operationResult, tolerantToUnknownProperties).ConfigureAwait(false);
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
        return DeserializeCompiledModelRoot(memStream, locationReference, operationResult, tolerantToUnknownProperties);
    }

    /// <inheritdoc />
    public Task<CkCompiledModelRoot> DeserializeCompiledModelRootAsync(Stream stream, string locationReference,
        OperationResult operationResult)
        => DeserializeCompiledModelRootAsync(stream, locationReference, operationResult, tolerantToUnknownProperties: false);

    /// <inheritdoc />
    public async Task<CkCompiledModelRoot> DeserializeCompiledModelRootAsync(Stream stream, string locationReference,
        OperationResult operationResult, bool tolerantToUnknownProperties)
    {
        var options = tolerantToUnknownProperties ? _tolerantOptions : _options;
        try
        {
            var ckModelRoot = await JsonSerializer.DeserializeAsync<CkCompiledModelRoot>(stream, options).ConfigureAwait(false);
            return ckModelRoot ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult);
        }
        catch (JsonException e)
        {
            CheckException(locationReference, operationResult, e);
            throw ModelParseException.CannotDeserializeModel(locationReference, operationResult, e);
        }
    }

    private CkCompiledModelRoot DeserializeCompiledModelRoot(Stream stream, string locationReference,
        OperationResult operationResult, bool tolerantToUnknownProperties)
    {
        var options = tolerantToUnknownProperties ? _tolerantOptions : _options;
        try
        {
            var ckModelRoot = JsonSerializer.Deserialize<CkCompiledModelRoot>(stream, options);
            return ckModelRoot ?? throw ModelParseException.DeserializedModelWasNull(locationReference, operationResult);
        }
        catch (JsonException e)
        {
            CheckException(locationReference, operationResult, e);
            throw ModelParseException.CannotDeserializeModel(locationReference, operationResult, e);
        }
    }


    private static void CheckException(string locationReference, OperationResult operationResult, JsonException e)
    {
        if (e.Data.Contains(Validation))
        {
            var evaluationResults = (EvaluationResults?)e.Data[Validation];
            if (evaluationResults != null)
            {
                if (!ValidateEvaluationResults(locationReference, operationResult, evaluationResults))
                {
                    throw ModelParseException.SchemaValidationFailed(locationReference, operationResult);
                }
            }
        }
    }

    private static bool ValidateEvaluationResults(string locationReference, OperationResult operationResult,
        EvaluationResults evaluationResults)
    {
        if (!evaluationResults.IsValid)
        {
            // In JsonSchema.Net 8.0, HasErrors was removed. Check for errors using Errors property.
            // Details may be null, and Errors is now Dictionary<string, string> (not nullable)
            var details = evaluationResults.Details;
            if (details != null)
            {
                foreach (var evaluationResult in details.Where(x => x.Errors != null && x.Errors.Count > 0))
                {
                    var path = evaluationResult.InstanceLocation.ToString();
                    var errorMessages = evaluationResult.Errors != null
                        ? string.Join(", ", evaluationResult.Errors.Values)
                        : string.Empty;
                    operationResult.AddMessage(MessageCodes.SchemaValidationError(locationReference, path, errorMessages));
                }
            }
        }

        return evaluationResults.IsValid;
    }
}