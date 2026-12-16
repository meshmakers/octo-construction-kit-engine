using System;
using System.Collections.Generic;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Repositories;

/// <summary>
///     AB#8902 - an entity read with an attribute selection holds only part of its attributes; a full write
///     (insert, replace) of it is refused where the write is created, a partial update stays allowed.
/// </summary>
public class EntityUpdateInfoAttributeProjectionTests
{
    private static readonly RtCkId<CkTypeId> CkTypeId = new("Test-1.0.0/Country");

    private static RtEntity Entity(bool projected)
    {
        return new RtEntity(CkTypeId, OctoObjectId.GenerateNewId(),
            new Dictionary<string, object?> { ["Name"] = "Austria" })
        {
            IsAttributeProjection = projected
        };
    }

    public static TheoryData<string> FullWrites => new()
    {
        "Replace", "ReplaceWithClearList", "ReplaceWithExpectedVersion", "InsertById", "InsertByCkTypeId"
    };

    private static EntityUpdateInfo<RtEntity> Create(string write, RtEntity entity)
    {
        var id = entity.ToRtEntityId();
        return write switch
        {
            "Replace" => EntityUpdateInfo<RtEntity>.CreateReplace(id, entity),
            "ReplaceWithClearList" => EntityUpdateInfo<RtEntity>.CreateReplace(id, entity, ["Secret"]),
            "ReplaceWithExpectedVersion" => EntityUpdateInfo<RtEntity>.CreateReplace(id, entity, 3UL),
            "InsertById" => EntityUpdateInfo<RtEntity>.CreateInsert(entity),
            "InsertByCkTypeId" => EntityUpdateInfo<RtEntity>.CreateInsert(CkTypeId, entity),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, null)
        };
    }

    [Theory]
    [MemberData(nameof(FullWrites))]
    public void FullWrite_OfProjectedEntity_IsRefused(string write)
    {
        var entity = Entity(projected: true);

        var exception = Assert.Throws<RuntimeRepositoryException>(() => Create(write, entity));

        Assert.Contains(entity.RtId.ToString(), exception.Message);
        Assert.Contains("attribute selection", exception.Message);
    }

    [Theory]
    [MemberData(nameof(FullWrites))]
    public void FullWrite_OfUnprojectedEntity_IsAllowed(string write)
    {
        var entity = Entity(projected: false);

        var updateInfo = Create(write, entity);

        Assert.Same(entity, updateInfo.RtEntity);
    }

    [Fact]
    public void PartialUpdates_OfProjectedEntity_AreAllowed()
    {
        var entity = Entity(projected: true);
        var id = entity.ToRtEntityId();

        Assert.Equal(EntityModOptions.Update, EntityUpdateInfo<RtEntity>.CreateUpdate(id, entity).ModOption);
        Assert.Equal(EntityModOptions.Update, EntityUpdateInfo<RtEntity>.CreateUpdate(id, entity, 3UL).ModOption);
        Assert.Equal(EntityModOptions.Update,
            EntityUpdateInfo<RtEntity>.CreateUpdate(id, entity, (IEnumerable<string>?)null).ModOption);
    }

    [Fact]
    public void Delete_IsAllowed()
    {
        var id = Entity(projected: true).ToRtEntityId();

        Assert.Equal(EntityModOptions.Delete, EntityUpdateInfo<RtEntity>.CreateDelete(id).ModOption);
    }
}
