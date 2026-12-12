using System.IO;
using System.Text.Json;
using app;
using Xunit;

namespace AntigravitySwitcher.Tests;

public class ProfileCatalogTests
{
    private static readonly DateOnly Earlier = new(2025, 12, 31);
    private static readonly DateOnly Later = new(2026, 1, 2);

    [Fact]
    public void GroupsByCalendarDayNewestFirstAndLeavesMissingDatesLast()
    {
        var catalog = new ProfileCatalog();
        catalog.Remember("one", Earlier);
        catalog.Remember("two", Later);
        catalog.Remember("three", Later, estimated: true);
        string[] targets = ["unknown", "one", "two", "three"];

        var groups = catalog.Group(targets, ProfileGrouping.CreatedOn).ToList();
        Assert.Equal(["02/01/2026", "31/12/2025", "Chưa rõ ngày"], groups.Select(g => g.Title));
        Assert.Equal(["two", "three"], groups[0].Targets);
        Assert.Equal(targets, Assert.Single(catalog.Group(targets, ProfileGrouping.None)).Targets);
    }

    [Fact]
    public void GroupsTagsWithoutCaseOrWhitespaceAndHandlesUntaggedProfiles()
    {
        var catalog = new ProfileCatalog();
        catalog.Edit("one", "  Thiết kế  ");
        catalog.Edit("two", "THIẾT KẾ");
        catalog.Edit("three", "A");
        catalog.Edit("four", "old");
        catalog.Edit("four", "  ");
        var groups = catalog.Group(["one", "two", "three", "four", "five"], ProfileGrouping.Tag).ToList();
        Assert.Equal(["A", "Thiết kế", "Chưa gán nhóm"], groups.Select(g => g.Title));
        Assert.Equal(["one", "two"], groups[1].Targets);
        Assert.Equal(["four", "five"], groups[2].Targets);
    }

    [Fact]
    public void TagAndFirstDateSurviveRefreshRenameAndRestart()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var catalog = new ProfileCatalog(path);
            catalog.Remember("original", Earlier, estimated: true);
            catalog.Edit("original", "Team");
            catalog.Rename("original", "saved@example.test");
            catalog.Save();
            Assert.DoesNotContain("saved@example.test", File.ReadAllText(path));

            var reloaded = new ProfileCatalog(path);
            reloaded.Remember("SAVED@example.test", Later);
            Assert.Equal(new ProfileDetails(Earlier, true, "Team"), reloaded.Get("saved@example.test"));
            reloaded.Edit("saved@example.test", "Team", Later);
            reloaded.Save();
            Assert.Equal(new ProfileDetails(Later, false, "Team"), new ProfileCatalog(path).Get("saved@example.test"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void DuplicateMergePreservesDestinationAndDeleteClearsMetadata()
    {
        var catalog = new ProfileCatalog();
        catalog.Remember("old", Later);
        catalog.Edit("existing", "Work", Earlier);
        catalog.Rename("old", "existing");
        Assert.Equal(new ProfileDetails(Earlier, false, "Work"), catalog.Get("existing"));
        Assert.Null(catalog.Get("old").CreatedOn);
        catalog.Remove("existing");
        catalog.Remember("existing", Later);
        Assert.Equal(new ProfileDetails(Later, false), catalog.Get("existing"));
    }

    [Fact]
    public void DamagedCatalogIsNotSilentlyOverwritten()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            File.WriteAllText(path, "{");
            Assert.ThrowsAny<JsonException>(() => new ProfileCatalog(path));
            Assert.Equal("{", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
