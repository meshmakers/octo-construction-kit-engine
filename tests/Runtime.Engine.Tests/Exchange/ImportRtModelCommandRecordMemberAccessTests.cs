using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Exchange;

/// <summary>
///     AB#8141 - the AB#8059 omission rule at record-member level: a caller upsert that omits a record member that only a CK
///     method may write (<c>MethodOnly</c> / <c>Hidden</c>) keeps the stored value (single record by position, record array by
///     record key, nested records), the system path does not, and a record array without a usable record key refuses the write
///     (message 141) instead of losing a stored value. Synthetic model: record <c>Item</c> (key <c>Key</c>; <c>Label</c>,
///     <c>Token</c> MethodOnly, nested <c>Detail</c> with <c>Pin</c> Hidden and <c>Note</c>), record <c>Loose</c> without a key
///     (<c>Label</c>, <c>Token</c> MethodOnly), record <c>HiddenKeyed</c> whose key is MethodOnly.
/// </summary>
public class ImportRtModelCommandRecordMemberAccessTests : IDisposable
{
    private const string Tenant = "tenant-rm";
    private const string JsonMimeType = "application/json";
    private const string ModelId = "Test-1.0.0";
    private static readonly RtCkId<CkTypeId> HolderType = new($"{ModelId}/Holder");
    private static readonly RtImportCallerContext Caller = RtImportCallerContext.UserInitiated("user-1");

    private static readonly CkRecordGraph Detail = Record("Detail", null,
        Attr("Note", null), Attr("Pin", CkAttributeAccessDto.Hidden));

    private static readonly CkRecordGraph Item = Record("Item", "Key",
        Attr("Key", null), Attr("Label", null), Attr("Token", CkAttributeAccessDto.MethodOnly),
        Attr("Detail", null, AttributeValueTypesDto.Record, Detail.CkRecordId),
        Attr("Details", null, AttributeValueTypesDto.RecordArray, Detail.CkRecordId));

    private static readonly CkRecordGraph Loose = Record("Loose", null,
        Attr("Label", null), Attr("Token", CkAttributeAccessDto.MethodOnly));

    private static readonly CkRecordGraph HiddenKeyed = Record("HiddenKeyed", "Key",
        Attr("Key", CkAttributeAccessDto.MethodOnly), Attr("Label", null), Attr("Token", CkAttributeAccessDto.MethodOnly));

    // Derived records (AB#8141 reopen): the declared records Entry / LooseBase have no protected member, the records derived
    // from them add one. An element of an array or a single record attribute may hold the derived record.
    private static readonly CkRecordGraph Entry = Record("Entry", "Key", Attr("Key", null), Attr("Label", null));

    private static readonly CkRecordGraph SpecialEntry = DerivedRecord("SpecialEntry", Entry, "Key",
        Attr("Key", null), Attr("Label", null), Attr("Token", CkAttributeAccessDto.MethodOnly));

    private static readonly CkRecordGraph LooseBase = Record("LooseBase", null, Attr("Label", null));

    private static readonly CkRecordGraph LooseSpecial = DerivedRecord("LooseSpecial", LooseBase, null,
        Attr("Label", null), Attr("Token", CkAttributeAccessDto.MethodOnly));

    // A record without any protected member whose nested record attribute may hold the derived SpecialEntry.
    private static readonly CkRecordGraph Wrapper = Record("Wrapper", null,
        Attr("Note", null), Attr("Inner", null, AttributeValueTypesDto.Record, Entry.CkRecordId));

    private static readonly CkRecordGraph Tagged = Record("Tagged", null,
        Attr("Label", null), Attr("Tags", null, AttributeValueTypesDto.StringArray));

    private static readonly CkRecordGraph[] AllRecords =
        [Detail, Item, Loose, HiddenKeyed, Entry, SpecialEntry, LooseBase, LooseSpecial, Wrapper, Tagged];

    private static readonly CkTypeGraph Holder = Type("Holder",
        Attr("Name", null),
        Attr("Single", null, AttributeValueTypesDto.Record, Item.CkRecordId),
        Attr("Items", null, AttributeValueTypesDto.RecordArray, Item.CkRecordId),
        Attr("Loose", null, AttributeValueTypesDto.RecordArray, Loose.CkRecordId),
        Attr("Keyed", null, AttributeValueTypesDto.RecordArray, HiddenKeyed.CkRecordId),
        Attr("Entries", null, AttributeValueTypesDto.RecordArray, Entry.CkRecordId),
        Attr("OneEntry", null, AttributeValueTypesDto.Record, Entry.CkRecordId),
        Attr("LooseEntries", null, AttributeValueTypesDto.RecordArray, LooseBase.CkRecordId),
        Attr("Wrapped", null, AttributeValueTypesDto.Record, Wrapper.CkRecordId),
        Attr("TaggedOne", null, AttributeValueTypesDto.Record, Tagged.CkRecordId));

    private static readonly CkTypeAttributeGraph[] AllRecordAttributes =
        Holder.AllAttributes.Values.Where(a => a.AttributeName != "Name").ToArray();

    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            File.Delete(file);
        }
    }

    private string TempFile()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        return path;
    }

    private static CkRecordGraph? Resolve(RtCkId<CkRecordId> id) =>
        AllRecords.FirstOrDefault(r => r.CkRecordId.ToRtCkId().FullName == id.FullName);

    private static IEnumerable<CkRecordGraph> Derived(RtCkId<CkRecordId> id) =>
        AllRecords.Where(r => r.BaseRecords.Any(b => b.BaseCkRecordId.ToRtCkId().FullName == id.FullName));

    private static Func<object?, object?> Convert(ICkCacheService cache) =>
        v => ImportRtModelCommand.ToTransportValue(cache, Tenant, v);

    // ---- pure walk ---------------------------------------------------------------------------------------------------

    [Fact]
    public void RecordArray_OmittedMethodOnlyMember_IsCarriedByRecordKey_AndNewElementsKeepNothing()
    {
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Items", new List<RtRecord>
        {
            StoredItem("a", "tok-a"), StoredItem("b", "tok-b")
        });
        var seed = Seed(existing, ("Items", new List<object> { ItemDto("b", "B2"), ItemDto("a", "A2"), ItemDto("c", "C") }));

        var count = ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing, AllRecordAttributes, Resolve,
            Convert(Cache()));

        Assert.Equal(2, count);
        var elements = ((List<object>)seed.Attributes.Single().Value!).Cast<RtRecordTcDto>().ToList();
        Assert.Equal("tok-b", Member(elements[0], "Token"));
        Assert.Equal("B2", Member(elements[0], "Label"));
        Assert.Equal("tok-a", Member(elements[1], "Token"));
        Assert.Null(Member(elements[2], "Token")); // new element: nothing stored
    }

    [Fact]
    public void RecordArray_ReorderedElements_KeepTheirOwnValue()
    {
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Items", new List<RtRecord> { StoredItem("a", "tok-a"), StoredItem("b", "tok-b") });
        var seed = Seed(existing, ("Items", new List<object> { ItemDto("b", "x") }));

        ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing, AllRecordAttributes, Resolve, Convert(Cache()));

        var only = ((List<object>)seed.Attributes.Single().Value!).Cast<RtRecordTcDto>().Single();
        Assert.Equal("tok-b", Member(only, "Token"));
    }

    [Fact]
    public void SingleRecord_OmittedMethodOnlyMember_IsCarried_AndNestedRecordsToo()
    {
        var stored = StoredItem("k", "tok", detailPin: "1234");
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Single", stored);
        var item = ItemDto("k", "L");
        var detail = new RtRecordTcDto { CkRecordId = Detail.CkRecordId.ToRtCkId() };
        detail.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Note"), Value = "n" });
        item.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Detail"), Value = detail });
        var seed = Seed(existing, ("Single", item));

        var count = ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing, AllRecordAttributes, Resolve,
            Convert(Cache()));

        Assert.Equal(2, count);
        var written = Assert.IsType<RtRecordTcDto>(seed.Attributes.Single().Value);
        Assert.Equal("tok", Member(written, "Token"));
        Assert.Equal("1234", Member(Assert.IsType<RtRecordTcDto>(MemberValue(written, "Detail")), "Pin"));
        Assert.Equal("n", Member(Assert.IsType<RtRecordTcDto>(MemberValue(written, "Detail")), "Note"));
    }

    [Fact]
    public void NestedRecordArray_IsMatchedByPosition_OfItsOwnParent_OrRefusedWhenKeyless()
    {
        // Details has no record key: the stored element holds a Hidden Pin, the seed writes an element -> refused.
        var storedItem = StoredItem("k", "tok");
        storedItem.SetAttributeRawValue("Details", new List<RtRecord> { StoredDetail("1234") });
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Single", storedItem);
        var item = ItemDto("k", "L");
        var detail = new RtRecordTcDto { CkRecordId = Detail.CkRecordId.ToRtCkId() };
        detail.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Note"), Value = "n" });
        item.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Details"), Value = new List<object> { detail } });
        var seed = Seed(existing, ("Single", item));

        var ex = Assert.Throws<ExchangeException>(() => ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing,
            AllRecordAttributes, Resolve, Convert(Cache())));

        Assert.Equal(141, ex.MessageNumber);
        Assert.Contains("Single.Details[0].Pin", ex.Message);
    }

    [Fact]
    public void KeylessNestedArray_ProtectedValueInALaterSiblingElement_IsStillFound()
    {
        // Review (CodeRabbit): sibling records of one record type must each be inspected, not only the first.
        var storedItem = StoredItem("k", "tok");
        storedItem.SetAttributeRawValue("Details", new List<RtRecord> { StoredDetail(null), StoredDetail("1234") });
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Single", storedItem);
        var item = ItemDto("k", "L");
        var detail = new RtRecordTcDto { CkRecordId = Detail.CkRecordId.ToRtCkId() };
        item.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Details"), Value = new List<object> { detail } });
        var seed = Seed(existing, ("Single", item));

        var ex = Assert.Throws<ExchangeException>(() => ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing,
            AllRecordAttributes, Resolve, Convert(Cache())));

        Assert.Equal(141, ex.MessageNumber);
        Assert.Contains("Single.Details[0].Pin", ex.Message);
    }

    [Fact]
    public void KeylessRecordArray_WithStoredProtectedValue_IsRefused_WithMessage141()
    {
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Loose", new List<RtRecord> { StoredLoose("l", "secret") });
        var seed = Seed(existing, ("Loose", new List<object> { LooseDto("l2") }));

        var ex = Assert.Throws<ExchangeException>(() => ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing,
            AllRecordAttributes, Resolve, Convert(Cache())));

        Assert.Equal(141, ex.MessageNumber);
        Assert.Contains("Loose[0].Token", ex.Message);
        Assert.Contains(existing.RtId.ToString(), ex.Messages.Single().MessageText);
    }

    [Fact]
    public void KeylessRecordArray_WithNothingStoredToKeep_IsAllowed()
    {
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Loose", new List<RtRecord> { StoredLoose("l", null) });
        var seed = Seed(existing, ("Loose", new List<object> { LooseDto("l2") }));

        var count = ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing, AllRecordAttributes, Resolve,
            Convert(Cache()));

        Assert.Equal(0, count);
    }

    [Fact]
    public void RecordArray_WhoseKeyIsMethodOnly_CannotBeMatched_AndIsRefused()
    {
        var stored = new RtRecord { CkRecordId = HiddenKeyed.CkRecordId.ToRtCkId() };
        stored.SetAttributeRawValue("Key", "k");
        stored.SetAttributeRawValue("Token", "t");
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Keyed", new List<RtRecord> { stored });
        var element = new RtRecordTcDto { CkRecordId = HiddenKeyed.CkRecordId.ToRtCkId() };
        element.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Label"), Value = "x" });
        var seed = Seed(existing, ("Keyed", new List<object> { element }));

        var ex = Assert.Throws<ExchangeException>(() => ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing,
            AllRecordAttributes, Resolve, Convert(Cache())));

        Assert.Equal(141, ex.MessageNumber);
    }

    [Fact]
    public void WithoutAConverter_TheSystemPath_CarriesNothing_AndRefusesNothing()
    {
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Items", new List<RtRecord> { StoredItem("a", "tok-a") });
        existing.SetAttributeRawValue("Loose", new List<RtRecord> { StoredLoose("l", "secret") });
        var seed = Seed(existing, ("Items", new List<object> { ItemDto("a", "A2") }),
            ("Loose", new List<object> { LooseDto("l2") }));

        var count = ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing, AllRecordAttributes, Resolve);

        Assert.Equal(0, count);
        var element = ((List<object>)seed.Attributes[0].Value!).Cast<RtRecordTcDto>().Single();
        Assert.Null(Member(element, "Token"));
    }

    [Fact]
    public void RecordHasSecretMembers_SeesMethodOnlyMembers_OnlyWhenAsked()
    {
        Assert.False(ImportRtModelCommand.RecordHasSecretMembers(Item, Resolve, []));
        Assert.True(ImportRtModelCommand.RecordHasSecretMembers(Item, Resolve, [], includeMethodOnlyMembers: true));
        Assert.True(ImportRtModelCommand.RecordHasSecretMembers(Detail, Resolve, [], includeMethodOnlyMembers: true));
    }

    // ---- through the import command ---------------------------------------------------------------------------------

    [Fact]
    public async Task CallerUpsert_OmittingARecordMethodOnlyMember_KeepsTheStoredValue_UnderBlankingPolicyAllow()
    {
        var h = new Harness();
        var stored = h.Store(("Items", new List<RtRecord> { StoredItem("a", "tok-a", detailPin: "9") }));
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Items", new List<object> { ItemDto("a", "A2") })));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, Caller, blankingPolicy: RtImportBlankingPolicy.Allow);

        var written = Assert.Single(h.Written);
        var element = Assert.Single((IEnumerable<RtRecord>)written.Attributes["Items"]!);
        Assert.Equal("A2", element.Attributes["Label"]);
        Assert.Equal("tok-a", element.Attributes["Token"]);
    }

    [Fact]
    public async Task SystemUpsert_DoesNotCarryTheRecordMember_AsBefore()
    {
        var h = new Harness();
        var stored = h.Store(("Items", new List<RtRecord> { StoredItem("a", "tok-a") }));
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Items", new List<object> { ItemDto("a", "A2") })));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var element = Assert.Single((IEnumerable<RtRecord>)Assert.Single(h.Written).Attributes["Items"]!);
        Assert.False(element.Attributes.TryGetValue("Token", out var token) && token != null);
    }

    [Fact]
    public async Task SystemUpsert_RecordWithNullRecordAndNullRecordArrayMembers_ThroughTheYamlSerializer_IsWritten()
    {
        var h = new Harness();
        var stored = h.Store();
        var itemWithNullMembers = ItemDto("a", "A");
        itemWithNullMembers.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Detail"), Value = null });
        itemWithNullMembers.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Details"), Value = null });
        await h.YamlRoundTripsAsync(HolderDto(stored.RtId, ("Name", "n"), ("Single", itemWithNullMembers)));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var writtenItem = Assert.IsType<RtRecord>(Assert.Single(h.Written).Attributes["Single"]);
        Assert.Equal("A", writtenItem.Attributes["Label"]);
        Assert.False(writtenItem.Attributes.ContainsKey("Detail"));
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<RtRecord>>(writtenItem.Attributes["Details"]));
    }

    [Fact]
    public async Task SystemUpsert_RecordWithAStringArrayMember_StoresTheList()
    {
        var h = new Harness();
        var stored = h.Store();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"),
            ("TaggedOne", TaggedDto("tagged", new List<object> { "Released", "Sent" }))));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var taggedRecord = Assert.IsType<RtRecord>(Assert.Single(h.Written).Attributes["TaggedOne"]);
        var storedTags = Assert.IsAssignableFrom<IEnumerable<string>>(taggedRecord.Attributes["Tags"]);
        Assert.Equal(new[] { "Released", "Sent" }, storedTags);
    }

    [Fact]
    public async Task SystemUpsert_ListForAStringRecordMember_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"),
            ("TaggedOne", TaggedDto(new List<object> { "first", "second" }, null))));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Label'", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_ListForAStringEntityAttribute_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", new List<object> { "first", "second" })));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Name'", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_RecordForAStringEntityAttribute_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", TaggedDto("tagged", null))));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Name'", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Theory]
    [InlineData("[\"first\",\"second\"]")]
    [InlineData("{\"text\":\"first\"}")]
    public async Task SystemUpsert_JsonElementListOrObjectForAStringEntityAttribute_IsRefused_AndWritesNothing(
        string structuredJson)
    {
        var h = new Harness();
        var stored = h.Store();
        var structuredElement = System.Text.Json.JsonDocument.Parse(structuredJson).RootElement.Clone();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", structuredElement)));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Name'", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_JsonElementTextForAStringEntityAttribute_StoresTheText()
    {
        var h = new Harness();
        var stored = h.Store();
        var textElement = System.Text.Json.JsonDocument.Parse("\"plain text\"").RootElement.Clone();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", textElement)));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        Assert.Equal("plain text", Assert.Single(h.Written).Attributes["Name"]);
    }

    [Fact]
    public async Task SystemUpsert_NestedListInAStringArrayRecordMember_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        var tagsWithANestedList = new List<object> { new List<object> { "Released" }, "Sent" };
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"),
            ("TaggedOne", TaggedDto("tagged", tagsWithANestedList))));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Tags'", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_RecordInAStringArrayRecordMember_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        var tagsWithARecord = new List<object> { TaggedDto("inner", null), "Sent" };
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"),
            ("TaggedOne", TaggedDto("tagged", tagsWithARecord))));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Tags'", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_ListForAStringMemberOfANestedRecord_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        var innerEntry = new RtRecordTcDto { CkRecordId = Entry.CkRecordId.ToRtCkId() };
        innerEntry.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Key"), Value = "a" });
        innerEntry.Attributes.Add(new RtAttributeTcDto
            { Id = AttrId("Label"), Value = new List<object> { "first", "second" } });
        var wrapper = new RtRecordTcDto { CkRecordId = Wrapper.CkRecordId.ToRtCkId() };
        wrapper.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Note"), Value = "n" });
        wrapper.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Inner"), Value = innerEntry });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Wrapped", wrapper)));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Label'", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_TextElementsForARecordArrayRecordMember_AreRefused_AndWriteNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        var itemWithTextDetails = new RtRecordTcDto { CkRecordId = Item.CkRecordId.ToRtCkId() };
        itemWithTextDetails.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Key"), Value = "k" });
        itemWithTextDetails.Attributes.Add(new RtAttributeTcDto
            { Id = AttrId("Details"), Value = new List<object> { "first", "second" } });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Single", itemWithTextDetails)));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Details'", refusal.Message);
        Assert.Contains("RecordArray", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_TextElementsForARecordArrayEntityAttribute_AreRefused_AndWriteNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"),
            ("Entries", new List<object> { "first", "second" })));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Entries'", refusal.Message);
        Assert.Contains("RecordArray", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_ListForARecordAttribute_IsDropped_AndTheRestIsWritten()
    {
        var h = new Harness();
        var stored = h.Store();
        var entryInAList = new List<object> { EntryDto("k", "A1") };
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("OneEntry", entryInAList)));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var written = Assert.Single(h.Written);
        Assert.Equal("n", written.Attributes["Name"]);
        Assert.False(written.Attributes.TryGetValue("OneEntry", out var droppedEntry) && droppedEntry != null);
    }

    [Fact]
    public async Task SystemUpsert_TextForARecordAttribute_IsDropped_AndTheRestIsWritten()
    {
        var h = new Harness();
        var stored = h.Store();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("OneEntry", "not a record")));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var written = Assert.Single(h.Written);
        Assert.Equal("n", written.Attributes["Name"]);
        Assert.False(written.Attributes.TryGetValue("OneEntry", out var droppedEntry) && droppedEntry != null);
    }

    [Fact]
    public async Task SystemUpsert_TextForARecordMemberOfARecord_IsDropped_AndTheRestOfTheRecordIsWritten()
    {
        var h = new Harness();
        var stored = h.Store();
        var wrapper = new RtRecordTcDto { CkRecordId = Wrapper.CkRecordId.ToRtCkId() };
        wrapper.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Note"), Value = "kept note" });
        wrapper.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Inner"), Value = "not a record" });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Wrapped", wrapper)));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var writtenWrapper = Assert.IsType<RtRecord>(Assert.Single(h.Written).Attributes["Wrapped"]);
        Assert.Equal("kept note", writtenWrapper.Attributes["Note"]);
        Assert.False(writtenWrapper.Attributes.TryGetValue("Inner", out var droppedInner) && droppedInner != null);
    }

    [Theory]
    [InlineData("single record")]
    [InlineData("empty text")]
    public async Task SystemUpsert_NonListValueForARecordArray_OverStoredRecords_IsRefused_AndKeepsTheStoredRecords(
        string valueShape)
    {
        var h = new Harness();
        var storedEntries = new List<RtRecord> { StoredEntry("a", "stored-a"), StoredEntry("b", "stored-b") };
        var stored = h.Store(("Entries", storedEntries));
        object nonListValue = valueShape == "single record" ? EntryDto("c", "C1") : string.Empty;
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Entries", nonListValue)));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Entries'", refusal.Message);
        Assert.Contains("is a RecordArray, but the value is not a list of records", refusal.Message);
        Assert.Empty(h.Written);
        var keptEntries = ((IEnumerable<RtRecord>)stored.Attributes["Entries"]!).ToList();
        Assert.Equal(["stored-a", "stored-b"], keptEntries.Select(entry => entry.Attributes["Label"]));
    }

    [Fact]
    public async Task SystemUpsert_RecordWithoutRecordIdForARecordAttribute_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        var mappingWithoutRecordId = new RtRecordTcDto();
        mappingWithoutRecordId.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Label"), Value = "A1" });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("OneEntry", mappingWithoutRecordId)));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'OneEntry'", refusal.Message);
        Assert.Contains("is a Record", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_RecordWithoutRecordIdInARecordArray_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        var mappingWithoutRecordId = new RtRecordTcDto();
        mappingWithoutRecordId.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Label"), Value = "A1" });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Entries", new List<object> { mappingWithoutRecordId })));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Entries'", refusal.Message);
        Assert.Contains("RecordArray", refusal.Message);
        Assert.Empty(h.Written);
    }

    private static RtRecordTcDto EntryDto(string key, string label)
    {
        var entryDto = new RtRecordTcDto { CkRecordId = Entry.CkRecordId.ToRtCkId() };
        entryDto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Key"), Value = key });
        entryDto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Label"), Value = label });
        return entryDto;
    }

    private static RtRecord StoredEntry(string key, string label)
    {
        var storedEntry = new RtRecord { CkRecordId = Entry.CkRecordId.ToRtCkId() };
        storedEntry.SetAttributeRawValue("Key", key);
        storedEntry.SetAttributeRawValue("Label", label);
        return storedEntry;
    }

    [Fact]
    public async Task SystemUpsert_JsonElementArrayOfRecordsForARecordArray_AsAMigrationAddStepDeliversIt_StoresTheRecords()
    {
        var h = new Harness();
        var stored = h.Store();
        var entriesAsMigrationJson = ToMigrationJsonElement(new List<object>
        {
            EntryJson(Entry, "a", "A1"), EntryJson(Entry, "b", "B1")
        });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Entries", entriesAsMigrationJson)));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var storedEntries = ((IEnumerable<RtRecord>)Assert.Single(h.Written).Attributes["Entries"]!).ToList();
        Assert.Equal(2, storedEntries.Count);
        Assert.Equal("A1", storedEntries[0].Attributes["Label"]);
        Assert.Equal("B1", storedEntries[1].Attributes["Label"]);
    }

    [Fact]
    public async Task SystemUpsert_JsonElementArrayWithATextElementForARecordArray_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store();
        var entriesAsMigrationJson = ToMigrationJsonElement(new List<object> { EntryJson(Entry, "a", "A1"), "second" });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Entries", entriesAsMigrationJson)));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert,
            blankingPolicy: RtImportBlankingPolicy.Allow));

        Assert.Contains("'Entries'", refusal.Message);
        Assert.Contains("RecordArray", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task SystemUpsert_JsonElementObjectForARecordAttribute_AsAMigrationAddStepDeliversIt_StoresTheRecord()
    {
        var h = new Harness();
        var stored = h.Store();
        var entryAsMigrationJson = ToMigrationJsonElement(EntryJson(Entry, "a", "A1"));
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("OneEntry", entryAsMigrationJson)));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var storedEntry = Assert.IsType<RtRecord>(Assert.Single(h.Written).Attributes["OneEntry"]);
        Assert.Equal("A1", storedEntry.Attributes["Label"]);
    }

    [Fact]
    public async Task SystemUpsert_JsonElementObjectWithoutRecordIdForARecordAttribute_IsDropped_AndTheRestIsWritten()
    {
        var h = new Harness();
        var stored = h.Store();
        var objectWithoutRecordId = ToMigrationJsonElement(new { label = "A1" });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("OneEntry", objectWithoutRecordId)));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var written = Assert.Single(h.Written);
        Assert.Equal("n", written.Attributes["Name"]);
        Assert.False(written.Attributes.TryGetValue("OneEntry", out var droppedEntry) && droppedEntry != null);
    }

    [Theory]
    [InlineData("{\"ckRecordId\":5,\"attributes\":[]}")]
    [InlineData("{\"ckRecordId\":\"\",\"attributes\":[]}")]
    [InlineData("[\"first\",\"second\"]")]
    [InlineData("\"a text\"")]
    public async Task SystemUpsert_JsonElementThatIsNoReadableRecordForARecordAttribute_IsDropped_AndTheRestIsWritten(
        string valueJson)
    {
        var h = new Harness();
        var stored = h.Store();
        var jsonValue = System.Text.Json.JsonDocument.Parse(valueJson).RootElement.Clone();
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("OneEntry", jsonValue)));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var written = Assert.Single(h.Written);
        Assert.Equal("n", written.Attributes["Name"]);
        Assert.False(written.Attributes.TryGetValue("OneEntry", out var droppedEntry) && droppedEntry != null);
    }

    [Fact]
    public async Task SystemUpsert_JsonElementRecordWithANestedRecordArrayMember_StoresTheNestedRecords()
    {
        var h = new Harness();
        var stored = h.Store();
        var itemWithNestedDetails = new
        {
            ckRecordId = Item.CkRecordId.ToRtCkId().SemanticVersionedFullName,
            attributes = new object[]
            {
                new { id = AttrId("Key").SemanticVersionedFullName, value = (object)"k" },
                new
                {
                    id = AttrId("Details").SemanticVersionedFullName,
                    value = (object)new[]
                    {
                        new
                        {
                            ckRecordId = Detail.CkRecordId.ToRtCkId().SemanticVersionedFullName,
                            attributes = new[] { new { id = AttrId("Note").SemanticVersionedFullName, value = "n1" } }
                        }
                    }
                }
            }
        };
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Single", ToMigrationJsonElement(itemWithNestedDetails))));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, blankingPolicy: RtImportBlankingPolicy.Allow);

        var storedItem = Assert.IsType<RtRecord>(Assert.Single(h.Written).Attributes["Single"]);
        var storedDetails = ((IEnumerable<RtRecord>)storedItem.Attributes["Details"]!).ToList();
        Assert.Equal("n1", Assert.Single(storedDetails).Attributes["Note"]);
    }

    private static object EntryJson(CkRecordGraph record, string key, string label)
    {
        return new
        {
            ckRecordId = record.CkRecordId.ToRtCkId().SemanticVersionedFullName,
            attributes = new[]
            {
                new { id = AttrId("Key").SemanticVersionedFullName, value = key },
                new { id = AttrId("Label").SemanticVersionedFullName, value = label }
            }
        };
    }

    private static System.Text.Json.JsonElement ToMigrationJsonElement(object value)
    {
        var camelCaseOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        return System.Text.Json.JsonSerializer.SerializeToElement(value, camelCaseOptions);
    }

    [Fact]
    public async Task JsonFileThroughTheRealStream_ListForAStringEntityAttribute_IsRefused_AndWritesNothing()
    {
        var h = new Harness(asyncRepository: true);
        var stored = h.Store();
        var file = await JsonFileAsync(HolderDto(stored.RtId, ("Name", new List<object> { "first", "second" })));

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand(new RtJsonSerializer())
            .ImportAsCallerAsync(h.Repository, file, JsonMimeType, ImportStrategy.Upsert, Caller));

        Assert.Contains("'Name'", refusal.Message);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task CallerUpsert_KeylessRecordArrayWithStoredValue_IsRefused_AndWritesNothing()
    {
        var h = new Harness();
        var stored = h.Store(("Loose", new List<RtRecord> { StoredLoose("l", "secret") }));
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Loose", new List<object> { LooseDto("l2") })));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(
            h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, Caller));

        Assert.Equal(141, ex.MessageNumber);
        Assert.Empty(h.Written);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task CallerUpsert_ExplicitValueForTheRecordMember_IsStillRefusedBy139()
    {
        var h = new Harness();
        var stored = h.Store(("Items", new List<RtRecord> { StoredItem("a", "tok-a") }));
        var dto = ItemDto("a", "A2");
        dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Token"), Value = "planted" });
        h.YamlReturns(HolderDto(stored.RtId, ("Items", new List<object> { dto })));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(
            h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, Caller));

        Assert.Equal(139, ex.MessageNumber);
        Assert.Empty(h.Written);
    }

    // ---- derived records (AB#8141 reopen) ----------------------------------------------------------------------------

    [Fact]
    public void RecordHasSecretMembers_SeesAProtectedMemberOfADerivedRecord_WhenGivenTheInheritors()
    {
        Assert.False(ImportRtModelCommand.RecordHasSecretMembers(Entry, Resolve, [], includeMethodOnlyMembers: true));
        Assert.True(ImportRtModelCommand.RecordHasSecretMembers(Entry, Resolve, [], includeMethodOnlyMembers: true,
            derivedRecords: Derived));
        Assert.False(ImportRtModelCommand.RecordHasSecretMembers(Entry, Resolve, [], derivedRecords: Derived));
    }

    [Fact]
    public async Task CallerUpsert_DerivedRecordInAnArray_OmittedMethodOnlyMember_KeepsTheStoredValue()
    {
        var h = new Harness();
        var stored = h.Store(("Entries", new List<RtRecord>
        {
            StoredEntry(SpecialEntry, "a", "tok-a"), StoredEntry(Entry, "b", null)
        }));
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Entries", new List<object>
        {
            EntryDto(SpecialEntry, "a", "A2"), EntryDto(Entry, "b", "B2")
        })));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, Caller, blankingPolicy: RtImportBlankingPolicy.Allow);

        var elements = ((IEnumerable<RtRecord>)Assert.Single(h.Written).Attributes["Entries"]!).ToList();
        Assert.Equal("A2", elements[0].Attributes["Label"]);
        Assert.Equal("tok-a", elements[0].Attributes["Token"]);
        Assert.False(elements[1].Attributes.TryGetValue("Token", out var none) && none != null);
    }

    [Fact]
    public async Task CallerUpsert_DerivedRecordInASingleRecordAttribute_OmittedMethodOnlyMember_KeepsTheStoredValue()
    {
        var h = new Harness();
        var stored = h.Store(("OneEntry", StoredEntry(SpecialEntry, "a", "tok-a")));
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("OneEntry", EntryDto(SpecialEntry, "a", "A2"))));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, Caller);

        var written = Assert.IsType<RtRecord>(Assert.Single(h.Written).Attributes["OneEntry"]);
        Assert.Equal("A2", written.Attributes["Label"]);
        Assert.Equal("tok-a", written.Attributes["Token"]);
    }

    [Fact]
    public async Task CallerUpsert_KeylessArrayOfADerivedRecordWithStoredValue_IsRefused_WithMessage141()
    {
        var h = new Harness();
        var stored = h.Store(("LooseEntries", new List<RtRecord> { StoredEntry(LooseSpecial, null, "secret") }));
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"),
            ("LooseEntries", new List<object> { EntryDto(LooseSpecial, null, "l2") })));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(
            h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, Caller));

        Assert.Equal(141, ex.MessageNumber);
        Assert.Contains("LooseEntries[0].Token", ex.Message);
        Assert.Empty(h.Written);
    }

    // ---- JSON stream (AB#8325) --------------------------------------------------------------------------------------
    // The JSON file is written in bulks. The repository of these tests answers asynchronously, as MongoDB does, so a bulk
    // write that is not awaited by the import would lose the refusal and let the call return before the write.

    [Fact]
    public async Task JsonCallerUpsert_KeylessRecordArrayWithStoredValue_IsRefusedWith141_AndWritesNothing()
    {
        var h = new Harness(asyncRepository: true);
        var stored = h.Store(("Loose", new List<RtRecord> { StoredLoose("l", "secret") }));
        h.JsonReturnsBulks([HolderDto(stored.RtId, ("Name", "n"), ("Loose", new List<object> { LooseDto("l2") }))]);

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(
            h.Repository, TempFile(), JsonMimeType, ImportStrategy.Upsert, Caller));

        Assert.Equal(141, ex.MessageNumber);
        Assert.Empty(h.Written);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task JsonCallerUpsert_KeylessArrayOfADerivedRecordWithStoredValue_IsRefusedWith141_AndWritesNothing()
    {
        var h = new Harness(asyncRepository: true);
        var stored = h.Store(("LooseEntries", new List<RtRecord> { StoredEntry(LooseSpecial, null, "secret") }));
        h.JsonReturnsBulks([HolderDto(stored.RtId, ("Name", "n"),
            ("LooseEntries", new List<object> { EntryDto(LooseSpecial, null, "l2") }))]);

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(
            h.Repository, TempFile(), JsonMimeType, ImportStrategy.Upsert, Caller));

        Assert.Equal(141, ex.MessageNumber);
        Assert.Contains("LooseEntries[0].Token", ex.Message);
        Assert.Empty(h.Written);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task JsonCallerUpsert_OmittingARecordMethodOnlyMember_KeepsTheStoredValue_WhenTheCallReturns()
    {
        var h = new Harness(asyncRepository: true);
        var stored = h.Store(("Items", new List<RtRecord> { StoredItem("a", "tok-a") }));
        h.JsonReturnsBulks([HolderDto(stored.RtId, ("Name", "n"), ("Items", new List<object> { ItemDto("a", "A2") }))]);

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), JsonMimeType, ImportStrategy.Upsert,
            Caller);

        var element = Assert.Single((IEnumerable<RtRecord>)Assert.Single(h.Written).Attributes["Items"]!);
        Assert.Equal("tok-a", element.Attributes["Token"]);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task JsonFileThroughTheRealStream_KeylessRecordArrayWithStoredValue_IsRefusedWith141()
    {
        // The real JSON reader: record values arrive as record transport objects, not as JSON objects (AB#8325).
        var h = new Harness(asyncRepository: true);
        var stored = h.Store(("Loose", new List<RtRecord> { StoredLoose("l", "secret") }));
        var file = await JsonFileAsync(HolderDto(stored.RtId, ("Name", "n"), ("Loose", new List<object> { LooseDto("l2") })));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand(new RtJsonSerializer())
            .ImportAsCallerAsync(h.Repository, file, JsonMimeType, ImportStrategy.Upsert, Caller));

        Assert.Equal(141, ex.MessageNumber);
        Assert.Empty(h.Written);
    }

    [Fact]
    public async Task JsonFileThroughTheRealStream_RecordArrayByKey_KeepsTheStoredValue()
    {
        var h = new Harness(asyncRepository: true);
        var stored = h.Store(("Items", new List<RtRecord> { StoredItem("a", "tok-a") }));
        var file = await JsonFileAsync(HolderDto(stored.RtId, ("Name", "n"), ("Items", new List<object> { ItemDto("a", "A2") })));

        await h.CreateCommand(new RtJsonSerializer()).ImportAsCallerAsync(h.Repository, file, JsonMimeType,
            ImportStrategy.Upsert, Caller);

        var element = Assert.Single((IEnumerable<RtRecord>)Assert.Single(h.Written).Attributes["Items"]!);
        Assert.Equal("A2", element.Attributes["Label"]);
        Assert.Equal("tok-a", element.Attributes["Token"]);
    }

    /// <summary>
    ///     Writes the entities as a JSON ImportRt file (the shape an export writes; the record values as JSON objects).
    /// </summary>
    private async Task<string> JsonFileAsync(params RtEntityTcDto[] entities)
    {
        static object? Json(object? value) => value switch
        {
            RtRecordTcDto record => new Dictionary<string, object?>
            {
                ["ckRecordId"] = record.CkRecordId.ToString(),
                ["attributes"] = record.Attributes.Select(a => new Dictionary<string, object?>
                    { ["id"] = a.Id.ToString(), ["value"] = Json(a.Value) }).ToList()
            },
            IEnumerable<object> list when value is not string => list.Select(Json).ToList(),
            _ => value
        };

        var root = new Dictionary<string, object?>
        {
            ["$schema"] = RtModelRootTcDto.RtSchemaUri,
            ["dependencies"] = Array.Empty<string>(),
            ["entities"] = entities.Select(e => new Dictionary<string, object?>
            {
                ["rtId"] = e.RtId.ToString(), ["ckTypeId"] = e.CkTypeId.ToString(),
                ["attributes"] = e.Attributes.Select(a => new Dictionary<string, object?>
                    { ["id"] = a.Id.ToString(), ["value"] = Json(a.Value) }).ToList()
            }).ToList()
        };
        var file = TempFile();
        await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(root),
            TestContext.Current.CancellationToken);
        return file;
    }

    [Fact]
    public async Task CallerUpsert_NestedDerivedRecord_OmittedMethodOnlyMember_KeepsTheStoredValue()
    {
        // Review (CodeRabbit): Wrapper declares no protected member and its nested Inner is declared as Entry; only the stored
        // SpecialEntry has Token. Selection and walk must both reach it.
        var h = new Harness();
        var storedWrapper = new RtRecord { CkRecordId = Wrapper.CkRecordId.ToRtCkId() };
        storedWrapper.SetAttributeRawValue("Note", "stored");
        storedWrapper.SetAttributeRawValue("Inner", StoredEntry(SpecialEntry, "a", "tok-a"));
        var stored = h.Store(("Wrapped", storedWrapper));
        var wrapper = new RtRecordTcDto { CkRecordId = Wrapper.CkRecordId.ToRtCkId() };
        wrapper.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Note"), Value = "new" });
        wrapper.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Inner"), Value = EntryDto(SpecialEntry, "a", "A2") });
        h.YamlReturns(HolderDto(stored.RtId, ("Name", "n"), ("Wrapped", wrapper)));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, Caller);

        var written = Assert.IsType<RtRecord>(Assert.Single(h.Written).Attributes["Wrapped"]);
        Assert.Equal("new", written.Attributes["Note"]);
        var inner = Assert.IsType<RtRecord>(written.Attributes["Inner"]);
        Assert.Equal("A2", inner.Attributes["Label"]);
        Assert.Equal("tok-a", inner.Attributes["Token"]);
    }

    [Fact]
    public void ElementThatChangesToTheBaseRecord_KeepsOnlyTheMembersOfItsNewRecord()
    {
        // The caller replaces a SpecialEntry by a plain Entry with the same key: like removing the element and adding a
        // new one, the new record declares no Token, so there is nothing to carry and nothing to refuse.
        var existing = StoredHolder();
        existing.SetAttributeRawValue("Entries", new List<RtRecord> { StoredEntry(SpecialEntry, "a", "tok-a") });
        var seed = Seed(existing, ("Entries", new List<object> { EntryDto(Entry, "a", "A2") }));
        var entries = Holder.AllAttributes.Values.Where(a => a.AttributeName == "Entries").ToArray();

        var count = ImportRtModelCommand.PreserveSecretRecordMembers(seed, existing, entries, Resolve, Convert(Cache()));

        Assert.Equal(0, count);
        var element = ((List<object>)seed.Attributes.Single().Value!).Cast<RtRecordTcDto>().Single();
        Assert.Null(Member(element, "Token"));
    }

    // ---- model helpers ----------------------------------------------------------------------------------------------

    private static RtCkId<CkAttributeId> AttrId(string name) => new CkId<CkAttributeId>($"{ModelId}/{name}").ToRtCkId();

    private static CkTypeAttributeGraph Attr(string name, CkAttributeAccessDto? access,
        AttributeValueTypesDto valueType = AttributeValueTypesDto.String, CkId<CkRecordId>? record = null)
    {
        var attrId = new CkId<CkAttributeId>($"{ModelId}/{name}");
        return new CkTypeAttributeGraph(attrId,
            new CkTypeAttributeDto { CkAttributeId = attrId, AttributeName = name, IsOptional = true, Access = access },
            new CkAttributeGraph(attrId,
                new CkAttributeDto { AttributeId = name, ValueType = valueType, ValueCkRecordId = record }));
    }

    private static CkRecordGraph Record(string name, string? key, params CkTypeAttributeGraph[] attrs) =>
        new(new CkId<CkRecordId>($"{ModelId}/{name}"), false, false, [], null, [], [],
            attrs.ToDictionary(a => a.CkAttributeId, a => a), name) { RecordKey = key };

    private static CkRecordGraph DerivedRecord(string name, CkRecordGraph baseRecord, string? key,
        params CkTypeAttributeGraph[] attrs)
    {
        var id = new CkId<CkRecordId>($"{ModelId}/{name}");
        return new CkRecordGraph(id, false, false, [new CkGraphRecordInheritance(id, baseRecord.CkRecordId, 0)],
            baseRecord.CkRecordId, [], [], attrs.ToDictionary(a => a.CkAttributeId, a => a), name) { RecordKey = key };
    }

    private static RtRecord StoredEntry(CkRecordGraph record, string? key, string? token)
    {
        var stored = new RtRecord { CkRecordId = record.CkRecordId.ToRtCkId() };
        if (key != null)
        {
            stored.SetAttributeRawValue("Key", key);
        }

        stored.SetAttributeRawValue("Label", "stored");
        if (token != null)
        {
            stored.SetAttributeRawValue("Token", token);
        }

        return stored;
    }

    private static RtRecordTcDto EntryDto(CkRecordGraph record, string? key, string label)
    {
        var dto = new RtRecordTcDto { CkRecordId = record.CkRecordId.ToRtCkId() };
        if (key != null)
        {
            dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Key"), Value = key });
        }

        dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Label"), Value = label });
        return dto;
    }

    private static CkTypeGraph Type(string name, params CkTypeAttributeGraph[] attrs) => new(
        new CkId<CkTypeId>($"{ModelId}/{name}"), false, false, true, [], null, null, [], [],
        attrs.ToDictionary(a => a.CkAttributeId, a => a), [], new CkGraphDirectedAssociations([]), name, false);

    private static RtEntity StoredHolder() => new(HolderType, OctoObjectId.GenerateNewId());

    private static RtRecord StoredItem(string key, string? token, string? detailPin = null)
    {
        var record = new RtRecord { CkRecordId = Item.CkRecordId.ToRtCkId() };
        record.SetAttributeRawValue("Key", key);
        record.SetAttributeRawValue("Label", "stored");
        record.SetAttributeRawValue("Token", token);
        if (detailPin != null)
        {
            record.SetAttributeRawValue("Detail", StoredDetail(detailPin));
        }

        return record;
    }

    private static RtRecord StoredDetail(string? pin)
    {
        var detail = new RtRecord { CkRecordId = Detail.CkRecordId.ToRtCkId() };
        detail.SetAttributeRawValue("Note", "stored-note");
        detail.SetAttributeRawValue("Pin", pin);
        return detail;
    }

    private static RtRecord StoredLoose(string label, string? token)
    {
        var record = new RtRecord { CkRecordId = Loose.CkRecordId.ToRtCkId() };
        record.SetAttributeRawValue("Label", label);
        record.SetAttributeRawValue("Token", token);
        return record;
    }

    private static RtRecordTcDto ItemDto(string key, string label)
    {
        var dto = new RtRecordTcDto { CkRecordId = Item.CkRecordId.ToRtCkId() };
        dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Key"), Value = key });
        dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Label"), Value = label });
        return dto;
    }

    private static RtRecordTcDto TaggedDto(object? label, object? tags)
    {
        var dto = new RtRecordTcDto { CkRecordId = Tagged.CkRecordId.ToRtCkId() };
        dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Label"), Value = label });
        if (tags != null)
        {
            dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Tags"), Value = tags });
        }

        return dto;
    }

    private static RtRecordTcDto LooseDto(string label)
    {
        var dto = new RtRecordTcDto { CkRecordId = Loose.CkRecordId.ToRtCkId() };
        dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId("Label"), Value = label });
        return dto;
    }

    private static RtEntityTcDto Seed(RtEntity existing, params (string Name, object? Value)[] attributes) =>
        HolderDto(existing.RtId, attributes);

    private static RtEntityTcDto HolderDto(OctoObjectId rtId, params (string Name, object? Value)[] attributes)
    {
        var dto = new RtEntityTcDto { RtId = rtId, CkTypeId = HolderType };
        foreach (var (name, value) in attributes)
        {
            dto.Attributes.Add(new RtAttributeTcDto { Id = AttrId(name), Value = value });
        }

        return dto;
    }

    private static object? MemberValue(RtRecordTcDto record, string name) =>
        record.Attributes.FirstOrDefault(a => a.Id.Equals(AttrId(name)))?.Value;

    private static object? Member(RtRecordTcDto record, string name) => MemberValue(record, name);

    private static ICkCacheService Cache()
    {
        var cache = A.Fake<ICkCacheService>();
        A.CallTo(() => cache.IsTenantLoaded(Tenant)).Returns(true);
        var holder = (CkTypeGraph?)Holder;
        A.CallTo(() => cache.GetRtCkType(Tenant, HolderType)).Returns(Holder);
        A.CallTo(() => cache.TryGetRtCkType(Tenant, HolderType, out holder)).Returns(true)
            .AssignsOutAndRefParameters(Holder);
        A.CallTo(() => cache.GetCkTypes(Tenant)).Returns(new List<CkTypeGraph> { Holder });
        A.CallTo(() => cache.GetCkRecords(Tenant)).Returns(AllRecords.ToList());
        foreach (var record in AllRecords)
        {
            var rtId = record.CkRecordId.ToRtCkId();
            CkRecordGraph? ignored;
            A.CallTo(() => cache.TryGetRtCkRecord(Tenant,
                    A<RtCkId<CkRecordId>>.That.Matches(id => id != null && id.FullName == rtId.FullName), out ignored))
                .Returns(true).AssignsOutAndRefParameters(record);
            A.CallTo(() => cache.GetRtCkRecord(Tenant,
                    A<RtCkId<CkRecordId>>.That.Matches(id => id != null && id.FullName == rtId.FullName)))
                .Returns(record);
        }

        A.CallTo(() => cache.EnsureModelIdRanges(Tenant, A<IEnumerable<CkModelIdVersionRange>>._))
            .Returns(new List<CkModelIdVersionRange>());
        return cache;
    }

    private sealed class Harness
    {
        public Harness(bool asyncRepository = false)
        {
            CkCache = Cache();
            A.CallTo(() => Repository.TenantId).Returns(Tenant);
            A.CallTo(() => Repository.GetSessionAsync()).Returns(Task.FromResult(Session));
            A.CallTo(() => Resolver.GetPolicyTableAsync(A<IRuntimeRepository>._))
                .Returns(Task.FromResult(new RtDataPolicyTable([])));
            A.CallTo(() => Repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
                .ReturnsLazily(call => Task.FromResult(new RtEntity(call.GetArgument<RtCkId<CkTypeId>>(0)!,
                    OctoObjectId.GenerateNewId())));
            A.CallTo(() => Repository.BulkInsertRtEntitiesAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
                    A<BulkOperationOptions>._))
                .Invokes(call => Written.AddRange(call.GetArgument<IEnumerable<RtEntity>>(1)!));
            A.CallTo(() => Repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                    A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
                .ReturnsLazily(async call =>
                {
                    if (asyncRepository)
                    {
                        // A real database answers later: the read completes after the caller's first await.
                        await Task.Delay(20).ConfigureAwait(false);
                    }

                    var ids = call.GetArgument<IReadOnlyList<OctoObjectId>>(2)!;
                    var items = ids.Where(Stored.ContainsKey).Select(id => Stored[id]).ToList();
                    return (IResultSet<RtEntity>)new ResultSet<RtEntity>(items, items.Count, null, null);
                });
        }

        public Dictionary<OctoObjectId, RtEntity> Stored { get; } = [];
        public ICkCacheService CkCache { get; }
        public IRuntimeRepository Repository { get; } = A.Fake<IRuntimeRepository>();
        public IDataPermissionResolver Resolver { get; } = A.Fake<IDataPermissionResolver>();
        public IRtYamlSerializer Yaml { get; } = A.Fake<IRtYamlSerializer>();
        public IRtJsonSerializer Json { get; } = A.Fake<IRtJsonSerializer>();
        public IOctoSession Session { get; } = A.Fake<IOctoSession>();
        public List<RtEntity> Written { get; } = [];

        public RtEntity Store(params (string Name, object? Value)[] attributes)
        {
            var entity = StoredHolder();
            entity.SetAttributeRawValue("Name", "stored");
            foreach (var (name, value) in attributes)
            {
                entity.SetAttributeRawValue(name, value);
            }

            Stored[entity.RtId] = entity;
            return entity;
        }

        public ImportRtModelCommand CreateCommand(IRtJsonSerializer? json = null) => new(
            NullLogger<ImportRtModelCommand>.Instance, CkCache, Yaml, json ?? Json, A.Fake<IRtImportAuditTrail>(),
            new RtImportOptions(), Resolver, A.Fake<IAuditEventSink>());

        public void YamlReturns(params RtEntityTcDto[] entities)
        {
            var root = new RtModelRootTcDto { Entities = entities.ToList() };
            A.CallTo(() => Yaml.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
                .Returns(Task.FromResult(root));
        }

        public async Task YamlRoundTripsAsync(params RtEntityTcDto[] entities)
        {
            var yamlSerializer = new RtYamlSerializer(new RtSchemaValidator());
            var root = new RtModelRootTcDto
            {
                Dependencies = { new CkModelIdVersionRange(ModelId) },
                Entities = entities.ToList()
            };
            var writtenYaml = new MemoryStream();
            await using (var streamWriter = new StreamWriter(writtenYaml, leaveOpen: true))
            {
                await yamlSerializer.SerializeAsync(streamWriter, root);
            }

            var yamlBytes = writtenYaml.ToArray();
            A.CallTo(() => Yaml.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
                .ReturnsLazily(() => yamlSerializer.DeserializeAsync(new MemoryStream(yamlBytes), "round-trip",
                    new OperationResult()));
        }

        public void JsonReturnsBulks(params RtEntityTcDto[][] bulks)
        {
            A.CallTo(() => Json.DeserializeStreamAsync(A<Stream>._, A<CancellationToken?>._))
                .ReturnsLazily(() => Task.FromResult<IRtDeserializeStream>(new FakeRtDeserializeStream(bulks)));
        }
    }
}
