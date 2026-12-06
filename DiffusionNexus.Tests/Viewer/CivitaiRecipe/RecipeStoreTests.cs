using DiffusionNexus.Civitai.Models;
using DiffusionNexus.UI.Services.CivitaiRecipe;
using DiffusionNexus.Domain.Services.UnifiedLogging;
using FluentAssertions;
using Moq;

namespace DiffusionNexus.Tests.Viewer.CivitaiRecipe;

/// <summary>#667: one folder per recipe — recipe.json next to the original — that survives restarts and moved profiles.</summary>
public sealed class RecipeStoreTests : IDisposable
{
    private static readonly DateTimeOffset PastedAt = new(2026, 10, 28, 9, 30, 0, TimeSpan.FromHours(2));

    private readonly string _root = Path.Combine(Directory.CreateTempSubdirectory("dn-recipe-store").FullName, "Recipes");
    private readonly RecipeStore _store;

    public RecipeStoreTests() => _store = new RecipeStore(_root, null);

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true); } catch { /* best-effort */ }
    }

    private static CivitaiImageRecipe Recipe(long id, string? originalPath = null)
    {
        var version = new CivitaiModelVersion
        {
            Id = 100, ModelId = 10, Name = "v1", BaseModel = "Krea 2",
            Files = [new CivitaiModelFile { Name = "foo.safetensors", Primary = true, Hashes = new CivitaiFileHashes { AutoV2 = "ABC1234567", SHA256 = "FFEE" } }],
        };
        var model = new CivitaiModel { Id = 10, Name = "Foo", Type = CivitaiModelType.LORA, ModelVersions = [version] };
        var use = new RecipeLoraUse("foo", "foo.safetensors", 0.7, "ABC1234567", 100, [0.7, 0.3]);
        return new CivitaiImageRecipe(
            id,
            new CivitaiModelImage { Id = id, Url = $"https://image.civitai.com/x/{id}.jpeg", Type = "image", BrowsingLevel = 8, Width = 1256, Height = 1672, Username = "purplelady", ModelVersionIds = [100] },
            8,
            originalPath,
            new ImageRecipeData { Format = RecipeFileFormat.Png, Source = RecipeDataSource.SettingsText, Prompt = "a cat", Seed = 832350830334358, Steps = 20, Loras = [use] },
            [new CivitaiRecipeResource(100, version, model, use, null), new CivitaiRecipeResource(200, null, null, null, CivitaiImageRecipeService.NotFoundText)],
            [new RecipeLoraUse("private", null, 0.3, null)],
            HasApiKey: true);
    }

    private string WriteFile(long id, string name, int length = 10)
    {
        var folder = _store.FolderFor(id);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }

    [Fact]
    public void SaveThenLoadAll_RoundTripsTheWholeRecipe()
    {
        var recipe = Recipe(5);

        _store.Save(recipe, PastedAt);
        var saved = new RecipeStore(_root, null).LoadAll().Single().Saved!;

        saved.Recipe.Should().BeEquivalentTo(recipe, o => o.Excluding(r => r.OriginalFilePath));
        saved.Recipe.Data.Seed.Should().Be(832350830334358);
        saved.Recipe.Resources[0].Model!.ModelVersions[0].Files[0].Hashes!.AutoV2.Should().Be("ABC1234567");
        saved.Recipe.Resources[0].Use!.AllWeights.Should().Equal(0.7, 0.3);
        saved.Kept.Should().BeFalse();
        saved.PastedAt.Should().Be(PastedAt);
        saved.FormatVersion.Should().Be(SavedRecipe.CurrentFormat);
    }

    [Fact]
    public void Save_KeepsExistingKeptFlag()
    {
        _store.Save(Recipe(5), PastedAt);
        _store.SetKept([5], true);

        _store.Save(Recipe(5), PastedAt.AddHours(1));

        _store.TryLoad(5)!.Saved!.Kept.Should().BeTrue();
    }

    [Fact]
    public void Save_Existing_MergesAndUpdatesPastedAt()
    {
        _store.Save(Recipe(5), PastedAt);
        _store.SetKept([5], true);
        var first = _store.TryLoad(5)!.Saved!.Recipe;
        var transient = first with
        {
            Resources = [new CivitaiRecipeResource(100, null, null, null, "429 Too Many Requests"), first.Resources[1]],
        };

        _store.Save(transient, PastedAt.AddHours(1));

        var saved = _store.TryLoad(5)!.Saved!;
        saved.Recipe.Resources[0].Model.Should().NotBeNull();
        saved.Recipe.Resources[0].LoadError.Should().BeNull();
        saved.PastedAt.Should().Be(PastedAt.AddHours(1));
        saved.Kept.Should().BeTrue();
    }

    [Fact]
    public void Update_DeletedRecipe_WritesNothing()
    {
        var changed = 0;
        _store.Changed += (_, _) => changed++;

        var result = _store.Update(Recipe(5));

        result.Should().BeNull();
        Directory.Exists(_store.FolderFor(5)).Should().BeFalse();
        changed.Should().Be(0);
    }

    [Fact]
    public void Update_KeepsPastedAtAndKept()
    {
        _store.Save(Recipe(5), PastedAt);
        _store.SetKept([5], true);

        _store.Update(Recipe(5) with { Rating = 1 });

        var saved = _store.TryLoad(5)!.Saved!;
        saved.PastedAt.Should().Be(PastedAt);
        saved.Kept.Should().BeTrue();
        saved.Recipe.Rating.Should().Be(1);
    }

    [Fact]
    public void SetKept_False_MovesBackToHistory()
    {
        _store.Save(Recipe(5), PastedAt);
        _store.SetKept([5], true);

        _store.SetKept([5], false);

        _store.TryLoad(5)!.Saved!.Kept.Should().BeFalse();
    }

    [Fact]
    public void LoadAll_FolderWithoutJson_IsBroken()
    {
        WriteFile(42, "original.png", length: 123);

        var entry = _store.LoadAll().Single();

        entry.ImageId.Should().Be(42);
        entry.IsBroken.Should().BeTrue();
        entry.ReadError.Should().NotBeNullOrEmpty();
        entry.SizeBytes.Should().Be(123);
    }

    [Fact]
    public void LoadAll_UnreadableJson_IsBroken()
    {
        File.WriteAllText(WriteFile(43, "recipe.json", 0), "{");

        var entry = _store.LoadAll().Single();

        entry.IsBroken.Should().BeTrue();
        entry.ReadError.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void LoadAll_IgnoresFoldersThatAreNotImageIds()
    {
        Directory.CreateDirectory(Path.Combine(_root, "notes"));

        _store.LoadAll().Should().BeEmpty();
    }

    [Fact]
    public void LoadAll_IgnoresIdsWithLeadingZeros()
    {
        // "0042" would read as id 42 beside the real "42": two cards with one id, and Delete would miss it.
        WriteFile(42, "original.png", length: 1);
        Directory.CreateDirectory(Path.Combine(_root, "0042"));

        _store.LoadAll().Should().ContainSingle().Which.Folder.Should().EndWith(Path.DirectorySeparatorChar + "42");
    }

    [Fact]
    public void LoadAll_NoRootYet_IsEmpty() => _store.LoadAll().Should().BeEmpty();

    [Fact]
    public void LoadAll_OriginalPathPointsIntoTheFolder()
    {
        var original = WriteFile(6, "original.png");
        _store.Save(Recipe(6, @"C:\elsewhere\x.png"), PastedAt);

        _store.LoadAll().Single().Saved!.Recipe.OriginalFilePath.Should().Be(original);
    }

    [Fact]
    public void LoadAll_NoOriginal_PathIsNull()
    {
        _store.Save(Recipe(6, @"C:\elsewhere\x.png"), PastedAt);

        _store.LoadAll().Single().Saved!.Recipe.OriginalFilePath.Should().BeNull();
    }

    [Fact]
    public void SizeIsTheSumOfTheFolder()
    {
        WriteFile(6, "original.png", length: 1000);

        var stored = _store.Save(Recipe(6), PastedAt);

        stored.SizeBytes.Should().Be(1000 + new FileInfo(Path.Combine(_store.FolderFor(6), "recipe.json")).Length);
        Directory.GetFiles(_store.FolderFor(6)).Should().NotContain(f => f.EndsWith(".tmp"));
    }

    [Fact]
    public void Delete_ReturnsBytesFreed_AndRemovesFolder()
    {
        WriteFile(6, "original.png", length: 1000);
        var stored = _store.Save(Recipe(6), PastedAt);

        var freed = _store.Delete([6]);

        freed.Should().Be(stored.SizeBytes);
        Directory.Exists(_store.FolderFor(6)).Should().BeFalse();
    }

    [Fact]
    public void Delete_MissingFolder_ReturnsZero() => _store.Delete([999]).Should().Be(0);

    [Fact]
    public void Save_SameImageTwice_OneFolder()
    {
        _store.Save(Recipe(7), PastedAt);
        _store.Save(Recipe(7), PastedAt);

        _store.LoadAll().Should().ContainSingle();
    }

    [Fact]
    public void Changed_RaisedOnSaveKeptAndDelete()
    {
        var raised = 0;
        _store.Changed += (_, _) => raised++;

        _store.Save(Recipe(8), PastedAt);
        _store.SetKept([8], true);
        _store.Delete([8]);

        raised.Should().Be(3);
    }

    [Fact]
    public void InFlightDownload_IsNotTheOriginal_NorCounted()
    {
        var original = WriteFile(6, "original.png", length: 100);
        WriteFile(6, "original.0123abcd.download", length: 5000);
        _store.Save(Recipe(6), PastedAt);

        var stored = _store.TryLoad(6)!;

        stored.Saved!.Recipe.OriginalFilePath.Should().Be(original);
        stored.SizeBytes.Should().Be(100 + new FileInfo(Path.Combine(_store.FolderFor(6), "recipe.json")).Length);
    }

    [Fact]
    public void InFlightDownloadOnly_MeansNoOriginal()
    {
        WriteFile(6, "original.0123abcd.download");
        _store.Save(Recipe(6), PastedAt);

        _store.TryLoad(6)!.Saved!.Recipe.OriginalFilePath.Should().BeNull();
    }

    [Fact]
    public void Save_WhenTheJsonIsLocked_LogsAndThrows_AndLeavesNoTempFile()
    {
        var logger = new Mock<IUnifiedLogger>();
        var store = new RecipeStore(_root, logger.Object);
        store.Save(Recipe(9), PastedAt);
        var json = Path.Combine(store.FolderFor(9), "recipe.json");

        using (new FileStream(json, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var act = () => store.Save(Recipe(9), PastedAt);
            act.Should().Throw<Exception>().Which.Should().Match<Exception>(e => e is IOException || e is UnauthorizedAccessException);
        }

        logger.Verify(l => l.Warn(LogCategory.FileSystem, "CivitaiRecipe", It.Is<string>(m => m.Contains("Recipe 9 could not be written")), It.IsAny<string?>()), Times.Once);
        Directory.GetFiles(store.FolderFor(9)).Should().NotContain(f => f.EndsWith(".tmp"));
    }

    /// <summary>
    /// #679: Defender or the search indexer opens a just-written recipe.json for a moment; a Keep right after a
    /// paste must wait that out instead of failing with "Access to the path is denied".
    /// </summary>
    [Fact]
    public void SetKept_WhileAnotherProcessBrieflyHoldsTheJson_StillWrites()
    {
        _store.Save(Recipe(3), PastedAt);
        var json = Path.Combine(_store.FolderFor(3), "recipe.json");
        var held = new FileStream(json, FileMode.Open, FileAccess.Read, FileShare.Read);
        // The hold is let go shortly after the store starts writing (recipe.json.tmp appears just before the first
        // move), on a dedicated thread. The old Task.Run + Task.Delay(100) release was started late by the thread
        // pool on a busy CI runner, the file stayed held past the store's whole retry window (under a second) and
        // the test failed. The 5 s cap only keeps a broken store from hanging the test in Join.
        var temp = json + ".tmp";
        var release = new Thread(() =>
        {
            var giveUpAt = Environment.TickCount64 + 5000;
            while (!File.Exists(temp) && Environment.TickCount64 < giveUpAt)
            {
                Thread.Sleep(5);
            }

            Thread.Sleep(30);
            held.Dispose();
        }) { IsBackground = true };
        release.Start();

        var act = () => _store.SetKept([3], true);

        try
        {
            act.Should().NotThrow();
        }
        finally
        {
            release.Join();
        }
        _store.TryLoad(3)!.Saved!.Kept.Should().BeTrue();
    }

    [Fact]
    public void SetKept_WhenALaterOneFails_StillRaisesChanged_ForTheOnesWritten()
    {
        _store.Save(Recipe(1), PastedAt);
        _store.Save(Recipe(2), PastedAt);
        var raised = 0;
        _store.Changed += (_, _) => raised++;

        using (new FileStream(Path.Combine(_store.FolderFor(2), "recipe.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var act = () => _store.SetKept([1, 2], true);
            act.Should().Throw<Exception>().Which.Should().Match<Exception>(e => e is IOException || e is UnauthorizedAccessException);
        }

        raised.Should().Be(1);
        _store.TryLoad(1)!.Saved!.Kept.Should().BeTrue();
    }

    /// <summary>Saves recipe <paramref name="id"/> and rewrites its json through <paramref name="edit"/>, as a hand edit or a newer build would.</summary>
    private string SaveAndEdit(long id, Action<System.Text.Json.Nodes.JsonObject> edit)
    {
        _store.Save(Recipe(id), PastedAt);
        var path = Path.Combine(_store.FolderFor(id), "recipe.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(json);
        File.WriteAllText(path, json.ToJsonString());
        return path;
    }

    [Theory]
    [InlineData("Image")]
    [InlineData("Data")]
    [InlineData("Resources")]
    [InlineData("UnlinkedLoras")]
    public void LoadAll_RecipePartMissing_IsBroken(string part)
    {
        SaveAndEdit(5, json => json["Recipe"]![part] = null);

        var entry = _store.LoadAll().Single();

        entry.IsBroken.Should().BeTrue();
        entry.ReadError.Should().Be("recipe.json holds no recipe.");
    }

    [Fact]
    public void LoadAll_NewerFormat_IsBroken_AndSaysSo()
    {
        SaveAndEdit(5, json => json["FormatVersion"] = SavedRecipe.CurrentFormat + 1);

        var entry = _store.LoadAll().Single();

        entry.IsBroken.Should().BeTrue();
        entry.IsNewerFormat.Should().BeTrue();
        entry.ReadError.Should().Be("Made by a newer version of DiffusionNexus");
    }

    [Fact]
    public void NewerFormat_IsNeverWritten()
    {
        var path = SaveAndEdit(5, json =>
        {
            json["FormatVersion"] = SavedRecipe.CurrentFormat + 1;
            json["SomethingNew"] = "kept as it is";
        });
        var before = File.ReadAllBytes(path);

        _store.SetKept([5], true);
        var save = () => _store.Save(Recipe(5), PastedAt);
        var update = () => _store.Update(Recipe(5));

        save.Should().Throw<InvalidOperationException>().WithMessage("*newer version of DiffusionNexus*");
        update.Should().Throw<InvalidOperationException>().WithMessage("*newer version of DiffusionNexus*");
        File.ReadAllBytes(path).Should().Equal(before);
    }

    [Fact]
    public void Read_DeletesAStaleTempFile_AndKeepsAFreshOne()
    {
        _store.Save(Recipe(5), PastedAt);
        _store.Save(Recipe(6), PastedAt);
        var stale = WriteFile(5, "recipe.json.tmp");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
        var fresh = WriteFile(6, "recipe.json.tmp");

        _store.LoadAll();

        File.Exists(stale).Should().BeFalse();
        File.Exists(fresh).Should().BeTrue("a save may be writing it right now");
    }

    /// <summary>Real recipe.json files are 250–300 KB: one ★ must not parse every other recipe again.</summary>
    [Fact]
    public void LoadAll_ReusesUnchangedRecipes_AndReadsAChangedOneAgain()
    {
        _store.Save(Recipe(1), PastedAt);
        _store.Save(Recipe(2), PastedAt);
        var before = _store.LoadAll().ToDictionary(s => s.ImageId);

        _store.SetKept([1], true);
        var after = _store.LoadAll().ToDictionary(s => s.ImageId);

        after[2].Should().BeSameAs(before[2]);
        after[1].Should().NotBeSameAs(before[1]);
        after[1].Saved!.Kept.Should().BeTrue();
    }

    /// <summary>An original as the recipe service leaves it before the save: in a staging folder of its own.</summary>
    private string Staged(long id, string name, int length = 10)
    {
        var folder = Path.Combine(_root, ".staging", $"{id}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }

    [Fact]
    public void Save_AdoptsTheStagedOriginal_AndRemovesTheStaging()
    {
        var staged = Staged(5, "original.png", length: 300);

        var stored = _store.Save(Recipe(5, staged), PastedAt);

        stored.Saved!.Recipe.OriginalFilePath.Should().Be(Path.Combine(_store.FolderFor(5), "original.png"));
        File.ReadAllBytes(stored.Saved.Recipe.OriginalFilePath!).Should().HaveCount(300);
        Directory.Exists(Path.GetDirectoryName(staged)).Should().BeFalse();
    }

    [Fact]
    public void Save_StagedOriginal_ReplacesTheOlderOriginal()
    {
        WriteFile(5, "original.jpg", length: 100);
        _store.Save(Recipe(5), PastedAt);

        _store.Save(Recipe(5, Staged(5, "original.png", length: 300)), PastedAt);

        Directory.GetFiles(_store.FolderFor(5), "original.*").Select(Path.GetFileName).Should().Equal("original.png");
        _store.TryLoad(5)!.SizeBytes.Should().Be(300 + new FileInfo(Path.Combine(_store.FolderFor(5), "recipe.json")).Length);
    }

    [Fact]
    public void LoadAll_IgnoresTheStagingFolder()
    {
        Staged(5, "original.png");

        _store.LoadAll().Should().BeEmpty();
    }

    [Fact]
    public void Construction_RemovesStaleStaging_AndKeepsAFreshOne()
    {
        var stale = Path.GetDirectoryName(Staged(5, "original.png"))!;
        var fresh = Path.GetDirectoryName(Staged(6, "original.png"))!;
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-25));

        _ = new RecipeStore(_root, null);

        Directory.Exists(stale).Should().BeFalse();
        Directory.Exists(fresh).Should().BeTrue("another running build may be downloading into it");
    }

    [Fact]
    public void IsDefiniteFailure_OnlyForGoneResources()
    {
        new CivitaiRecipeResource(1, null, null, null, CivitaiImageRecipeService.NotFoundText).IsDefiniteFailure.Should().BeTrue();
        new CivitaiRecipeResource(1, null, null, null, CivitaiImageRecipeService.NoLongerAvailableText).IsDefiniteFailure.Should().BeTrue();
        new CivitaiRecipeResource(1, null, null, null, "429 Too Many Requests").IsDefiniteFailure.Should().BeFalse();
        new CivitaiRecipeResource(1, null, null, null, null).IsDefiniteFailure.Should().BeFalse();
    }
}
