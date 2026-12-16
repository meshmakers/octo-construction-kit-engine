using System;
using System.Collections;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Repositories;

/// <summary>
///     AB#8902 - the opt-in attribute selection of <see cref="RtEntityQueryOptions" />.
/// </summary>
public class RtEntityQueryOptionsSelectAttributesTests
{
    [Fact]
    public void Create_WithoutSelection_ReadsEveryAttribute()
    {
        Assert.Null(RtEntityQueryOptions.Create().SelectedAttributes);
    }

    [Fact]
    public void SelectAttributes_KeepsFirstOrderAndDropsCaseInsensitiveDuplicates()
    {
        var options = RtEntityQueryOptions.Create()
            .SelectAttributes("Name", "ISOCode")
            .SelectAttributes("name", "TimeRange.From");

        Assert.Equal(["Name", "ISOCode", "TimeRange.From"], options.SelectedAttributes);
    }

    [Fact]
    public void SelectAttributes_WithNothing_IsAnEmptySelectionNotAll()
    {
        var options = RtEntityQueryOptions.Create().SelectAttributes();

        Assert.NotNull(options.SelectedAttributes);
        Assert.Empty(options.SelectedAttributes!);
    }

    [Fact]
    public void SelectAttributes_EmptyName_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => RtEntityQueryOptions.Create().SelectAttributes("Name", " "));
    }

    [Fact]
    public void SelectedAttributes_IsAnOrderedList_ForTheReflectiveBatchKey()
    {
        // The asset repository renders the options reflectively as a DataLoader batch key and walks only lists
        // (ordered) and platform types; a set or dictionary would make every nested navigation unbatched.
        var options = RtEntityQueryOptions.Create().SelectAttributes("Name");

        Assert.IsAssignableFrom<IList>(options.SelectedAttributes);
    }
}
