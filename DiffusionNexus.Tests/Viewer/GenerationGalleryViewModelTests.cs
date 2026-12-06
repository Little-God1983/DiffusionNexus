using System.Globalization;
using DiffusionNexus.DataAccess.Data;
using DiffusionNexus.Domain.Entities;
using DiffusionNexus.Domain.Services;
using DiffusionNexus.Domain.Services.UnifiedLogging;
using DiffusionNexus.Infrastructure.Services;
using DiffusionNexus.Service.Services;
using DiffusionNexus.UI.Services;
using DiffusionNexus.UI.ViewModels;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using DiffusionNexus.Service.Services.Imaging;
using SkiaSharp;

namespace DiffusionNexus.Tests.Viewer;

/// <summary>
/// Unit tests for <see cref="GenerationGalleryViewModel"/>.
/// </summary>
public class GenerationGalleryViewModelTests : IDisposable
{
    private readonly List<string> _tempPaths = [];

    [Fact]
    public async Task LoadMediaAsync_NoEnabledSources_ShowsConfigurationMessage()
    {
        var settings = new AppSettings
        {
            ImageGalleries = new List<ImageGallery>
            {
                new() { FolderPath = "C:\\Missing", IsEnabled = false }
            }
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var mockEventAggregator = new Mock<IDatasetEventAggregator>();
        var mockDatasetState = new Mock<IDatasetState>();
        var viewModel = new GenerationGalleryViewModel(mockSettings.Object, mockEventAggregator.Object, mockDatasetState.Object, null);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.MediaItems.Should().BeEmpty();
        viewModel.NoMediaMessage.Should().Contain("Settings");
    }


    [Fact]
    public async Task LoadMediaAsync_LoadsMediaFromEnabledSourcesOnly()
    {
        var enabledPath = CreateTempDirectory();
        var disabledPath = CreateTempDirectory();

        var enabledImage = Path.Combine(enabledPath, "alpha.png");
        var enabledVideo = Path.Combine(enabledPath, "beta.mp4");
        var disabledImage = Path.Combine(disabledPath, "ignored.jpg");

        File.WriteAllText(enabledImage, "test");
        File.WriteAllText(enabledVideo, "test");
        File.WriteAllText(disabledImage, "test");

        var settings = new AppSettings
        {
            ImageGalleries = new List<ImageGallery>
            {
                new() { FolderPath = enabledPath, IsEnabled = true, Order = 0 },
                new() { FolderPath = disabledPath, IsEnabled = false, Order = 1 }
            }
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var mockEventAggregator = new Mock<IDatasetEventAggregator>();
        var mockDatasetState = new Mock<IDatasetState>();
        var viewModel = new GenerationGalleryViewModel(mockSettings.Object, mockEventAggregator.Object, mockDatasetState.Object, null);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.MediaItems.Select(item => item.FilePath).Should().Contain(enabledImage);
        viewModel.MediaItems.Select(item => item.FilePath).Should().Contain(enabledVideo);
        viewModel.MediaItems.Select(item => item.FilePath).Should().NotContain(disabledImage);
    }

    [Fact]
    public async Task SelectedSortOption_SortsByNameAndCreationDate()
    {
        var galleryPath = CreateTempDirectory();
        var olderFile = Path.Combine(galleryPath, "alpha.png");
        var newerFile = Path.Combine(galleryPath, "beta.png");

        File.WriteAllText(olderFile, "test");
        File.WriteAllText(newerFile, "test");

        var oldTime = DateTime.UtcNow.AddDays(-2);
        var newTime = DateTime.UtcNow.AddDays(-1);
        File.SetCreationTimeUtc(olderFile, oldTime);
        File.SetCreationTimeUtc(newerFile, newTime);

        var settings = new AppSettings
        {
            ImageGalleries = new List<ImageGallery>
            {
                new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }
            }
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var mockEventAggregator = new Mock<IDatasetEventAggregator>();
        var mockDatasetState = new Mock<IDatasetState>();
        var viewModel = new GenerationGalleryViewModel(mockSettings.Object, mockEventAggregator.Object, mockDatasetState.Object, null);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectedSortOption = "Name";
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.First().FilePath.Should().Be(olderFile);

        viewModel.SelectedSortOption = "Creation date";
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.First().FilePath.Should().Be(newerFile);
    }

    [Fact]
    public void OpenFolderInExplorerCommand_WhenNoSelection_CannotExecute()
    {
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "test.png");
        File.WriteAllText(image, "test");

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null);

        viewModel.OpenFolderInExplorerCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task OpenFolderInExplorerCommand_WhenImageSelected_CanExecute()
    {
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "test.png");
        File.WriteAllText(image, "test");

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectWithModifiers(viewModel.MediaItems[0], false, false);

        viewModel.OpenFolderInExplorerCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task OpenFolderInExplorerCommand_MoreThan3Origins_ShowsConfirmDialog()
    {
        // Create 4 distinct folders to trigger the warning
        var folders = Enumerable.Range(0, 4).Select(_ => CreateTempDirectory()).ToList();
        foreach (var folder in folders)
        {
            File.WriteAllText(Path.Combine(folder, "img.png"), "test");
        }

        var settings = new AppSettings
        {
            ImageGalleries = folders.Select((f, i) => new ImageGallery
            {
                FolderPath = f, IsEnabled = true, Order = i
            }).ToList()
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(false);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null);
        viewModel.DialogService = mockDialog.Object;
        viewModel.ProcessLauncher = new Mock<IProcessLauncher>().Object;

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        // Select all items (one per folder = 4 distinct origins)
        viewModel.SelectWithModifiers(viewModel.MediaItems[0], false, false);
        for (var i = 1; i < viewModel.MediaItems.Count; i++)
        {
            viewModel.SelectWithModifiers(viewModel.MediaItems[i], false, true);
        }

        await viewModel.OpenFolderInExplorerCommand.ExecuteAsync(null);

        mockDialog.Verify(d => d.ShowConfirmAsync(
            "Open Multiple Folders",
            It.Is<string>(msg => msg.Contains("4"))), Times.Once);
    }

    [Fact]
    public async Task OpenFolderInExplorerCommand_3OrFewerOrigins_NoConfirmDialog()
    {
        // Create 2 distinct folders — should not trigger the warning
        var folders = Enumerable.Range(0, 2).Select(_ => CreateTempDirectory()).ToList();
        foreach (var folder in folders)
        {
            File.WriteAllText(Path.Combine(folder, "img.png"), "test");
        }

        var settings = new AppSettings
        {
            ImageGalleries = folders.Select((f, i) => new ImageGallery
            {
                FolderPath = f, IsEnabled = true, Order = i
            }).ToList()
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var mockDialog = new Mock<IDialogService>();

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null);
        viewModel.DialogService = mockDialog.Object;
        viewModel.ProcessLauncher = new Mock<IProcessLauncher>().Object;

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectWithModifiers(viewModel.MediaItems[0], false, false);
        for (var i = 1; i < viewModel.MediaItems.Count; i++)
        {
            viewModel.SelectWithModifiers(viewModel.MediaItems[i], false, true);
        }

        await viewModel.OpenFolderInExplorerCommand.ExecuteAsync(null);

        mockDialog.Verify(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task WhenShowFavoritesOnlyEnabled_ThenOnlyFavoriteItemsShown()
    {
        var galleryPath = CreateTempDirectory();
        var favImage = Path.Combine(galleryPath, "fav.png");
        var normalImage = Path.Combine(galleryPath, "normal.png");
        File.WriteAllText(favImage, "test");
        File.WriteAllText(normalImage, "test");

        var favoritesService = new ImageFavoritesService();
        await favoritesService.SetFavoriteAsync(favImage, true);

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: favoritesService);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.MediaItems.Should().HaveCount(2);

        viewModel.ShowFavoritesOnly = true;
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().ContainSingle();
        viewModel.MediaItems[0].FilePath.Should().Be(favImage);
    }

    [Fact]
    public async Task MediaTypeFilter_ShowsOnlyTheChosenKind_AndAllRestoresBoth()
    {
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "still.png");
        var video = Path.Combine(galleryPath, "clip.mp4");
        File.WriteAllText(image, "test");
        File.WriteAllText(video, "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.MediaTypeFilter.Should().Be(GalleryMediaTypeFilter.All, "the gallery opens showing everything");
        viewModel.MediaItems.Should().HaveCount(2);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Images));
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.Select(i => i.FilePath).Should().Equal(image);
        viewModel.IsMediaTypeFilterImages.Should().BeTrue();
        viewModel.IsMediaTypeFilterAll.Should().BeFalse();

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.Select(i => i.FilePath).Should().Equal(video);
        viewModel.IsMediaTypeFilterVideos.Should().BeTrue();

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.All));
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.Should().HaveCount(2);
        viewModel.IsMediaTypeFilterAll.Should().BeTrue();
    }

    [Fact]
    public async Task MediaTypeFilter_CombinesWithFavoritesOnly()
    {
        var galleryPath = CreateTempDirectory();
        var favImage = Path.Combine(galleryPath, "fav.png");
        var favVideo = Path.Combine(galleryPath, "fav.mp4");
        var plainVideo = Path.Combine(galleryPath, "plain.mp4");
        File.WriteAllText(favImage, "test");
        File.WriteAllText(favVideo, "test");
        File.WriteAllText(plainVideo, "test");

        var favoritesService = new ImageFavoritesService();
        await favoritesService.SetFavoriteAsync(favImage, true);
        await favoritesService.SetFavoriteAsync(favVideo, true);

        var viewModel = CreateGalleryViewModel(galleryPath, favoritesService: favoritesService);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.ShowFavoritesOnly = true;
        viewModel.MediaTypeFilter = GalleryMediaTypeFilter.Videos;
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Select(i => i.FilePath).Should().Equal(favVideo);
    }

    [Fact]
    public async Task MediaTypeFilter_GalleryWithoutThatKind_BlamesTheFilterNotTheFolders()
    {
        // Selecting Videos over a gallery of stills empties the grid. The
        // generic "No media found … check Settings" text would send the user
        // to reconfigure folders that are fine — the empty state has to name
        // the Show filter instead.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "still.png"), "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("no videos").And.Contain("'All'");
        viewModel.NoMediaMessage.Should().NotContain("Settings");
        viewModel.ShowConfigureFoldersHint.Should().BeFalse("the folders are not the problem");
    }

    [Fact]
    public async Task MediaTypeFilter_KindHiddenByDateFilter_NamesTheDateFilter()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "new.png"), "test");
        var oldVideo = Path.Combine(galleryPath, "old.mp4");
        File.WriteAllText(oldVideo, "test");
        File.SetCreationTimeUtc(oldVideo, DateTime.UtcNow.AddYears(-1));

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("No videos match")
            .And.Contain("Last 3 Months");
        viewModel.NoMediaMessage.Should().NotContain("Settings");
    }

    [Fact]
    public async Task MediaTypeFilter_VideosWithTagFilter_ExplainsVideosAreNotTagIndexed()
    {
        // Only images are tag-indexed, so a tag chip can never match a video.
        // Videos + a chip is always empty; "build the tag index" or "widen the
        // date filter" would both be wrong advice.
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "dog.png");
        File.WriteAllText(image, "test");
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { image });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.ToggleTagFilterCommand.Execute("dog");
        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("Videos are not tag-indexed");
        viewModel.NoMediaMessage.Should().NotContain("All Time");
    }

    [Fact]
    public async Task MediaTypeFilter_Images_DoesNotWarnAboutHiddenUntaggableVideos()
    {
        // The drawer's warning is about images and tags. Videos are never
        // tag-indexed, so the videos Show = Images leaves out are not
        // "images and tags hidden" — warning about them would keep the
        // banner up for as long as the user stays in the view they chose.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "still.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SelectedDateFilter = "All Time";

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Images));
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().ContainSingle();
        viewModel.HasHiddenTagMatches.Should().BeFalse();
    }

    [Fact]
    public async Task MediaTypeFilter_EmptyGallery_KeepsTheFolderGuidance()
    {
        // No files at all: "Set Show to 'All' to see everything else" would
        // be wrong — there is nothing else — and the Settings hint is the fix.
        var galleryPath = CreateTempDirectory();

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Images));
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("Settings").And.NotContain("Show");
        viewModel.ShowConfigureFoldersHint.Should().BeTrue();
    }

    [Fact]
    public async Task MediaTypeFilter_VideosOverStillsWithHideNsfw_StillBlamesTheShowFilter()
    {
        // Hide NSFW counts as an active drawer filter, so the drawer's
        // empty-state branch used to win and list date/search/favorites/NSFW
        // — none of which is the cause — without ever naming Show.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "still.png"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));
        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("no videos").And.Contain("'All'");
    }

    [Fact]
    public async Task FailedTagQuery_ItsStatusMessageClearsOnceTheIndexAnswersAgain()
    {
        // #686 review: the "Tag filter unavailable" text stayed after a later
        // pass queried the index fine and filled the grid again.
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "still.png");
        File.WriteAllText(image, "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.SetupSequence(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("index locked"))
            .ReturnsAsync(new[] { image });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SelectedDateFilter = "All Time";
        await viewModel.WaitForSortingAsync();

        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        viewModel.StatusMessage.Should().Contain("Tag filter unavailable", "precondition: the first query failed");

        viewModel.SelectedSortOption = "Name";
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().ContainSingle();
        viewModel.StatusMessage.Should().BeNull("the index answered again, so the failure text no longer describes the grid");
    }

    [Fact]
    public async Task FailedTagQuery_ClearingItsMessage_BringsBackTheTagCloudsFailure()
    {
        // #686 review: the newest tag-cloud refresh failed, then a filter pass
        // failed and wrote its own text over the cloud's. When the next pass
        // worked it cleared the status completely, and the drawer showed an
        // old (here: empty) cloud with nothing saying its refresh had failed.
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "still.png");
        File.WriteAllText(image, "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("index locked"));
        mockTagIndex.SetupSequence(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("index locked"))
            .ReturnsAsync(new[] { image });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SelectedDateFilter = "All Time";
        await viewModel.WaitForSortingAsync();

        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        await viewModel.WaitForTagCloudRefreshAsync();
        viewModel.StatusMessage.Should().Contain("Tag cloud unavailable", "precondition: the cloud refresh failed");

        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        viewModel.StatusMessage.Should().Contain("Tag filter unavailable", "precondition: the filter query failed");

        viewModel.SelectedSortOption = "Name";
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().ContainSingle();
        viewModel.StatusMessage.Should().Contain("Tag cloud unavailable",
            "the filter works again, but the newest cloud refresh still failed");
    }

    [Fact]
    public async Task FailedTagQuery_GetsItsOwnEmptyState_NotTagIndexingAdvice()
    {
        // A failed tag-index query empties the grid on purpose (fail closed).
        // The status message lives inside the drawer, so with the drawer
        // closed the grid text is the only explanation: it must name the
        // failure, not "videos are not tag-indexed" or "build the tag index".
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("index locked"));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.StatusMessage.Should().Contain("Tag filter unavailable");
        viewModel.NoMediaMessage.Should().Contain("could not be queried")
            .And.NotContain("not tag-indexed")
            .And.NotContain("build the tag index");
    }

    [Fact]
    public async Task MediaTypeFilter_Videos_HidesTheTagCloudAndSaysWhy()
    {
        // With Show = Videos no chip can match anything (videos carry no
        // tags). The cloud is hidden outright — not left to the scoped counts,
        // which keep every chip visible and clickable before tag data is
        // hydrated — and the drawer says why.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.ShowVideosNotTagIndexedNote.Should().BeFalse();

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();
        viewModel.ShowVideosNotTagIndexedNote.Should().BeTrue("the view hides the cloud on this flag and shows the note");
    }

    [Fact]
    public async Task FilteredMatchCountText_NamesWhatTheResultHolds()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "b.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.FilteredMatchCountText.Should().Be("2 images and 1 video match");

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();
        viewModel.FilteredMatchCountText.Should().Be("1 video matches");

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Images));
        await viewModel.WaitForSortingAsync();
        viewModel.FilteredMatchCountText.Should().Be("2 images match");

        viewModel.SearchText = "nothing-has-this-name";
        await viewModel.WaitForSortingAsync();
        viewModel.FilteredMatchCountText.Should().Be("0 images match");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ItemsAFilterHides_DoNotComeBackSelected(bool ctrlClick, bool shiftClick)
    {
        // Select both stills, switch to Videos, click the video (plain, Ctrl
        // or Shift), switch back: only the video may be selected. Hidden
        // items kept their selection out of sight, and Delete Selected would
        // then have removed all three.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "b.png"), "test");
        var video = Path.Combine(galleryPath, "clip.mp4");
        File.WriteAllText(video, "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Images));
        await viewModel.WaitForSortingAsync();
        viewModel.SelectAllCommand.Execute(null);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();
        viewModel.SelectWithModifiers(viewModel.MediaItems.Single(), isShiftPressed: shiftClick, isCtrlPressed: ctrlClick);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.All));
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Where(i => i.IsSelected).Select(i => i.FilePath).Should().Equal(video);
        viewModel.SelectionCount.Should().Be(1);
    }

    [Fact]
    public async Task ItemsAFilterHides_AreDeselectedEvenWithoutAClick()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Images));
        await viewModel.WaitForSortingAsync();
        viewModel.SelectAllCommand.Execute(null);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();
        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.All));
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().NotContain(i => i.IsSelected);
    }

    [Fact]
    public async Task DeletingTheLastVisibleItem_RefreshesTheEmptyState()
    {
        // The empty-state text was only written by a filter pass, so deleting
        // the last item a Show view held left the pass's "No media found …
        // check Settings" fallback on screen over a gallery full of images.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "still.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);

        var viewModel = CreateGalleryViewModel(galleryPath);
        viewModel.DialogService = mockDialog.Object;
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();
        await viewModel.DeleteImageCommand.ExecuteAsync(viewModel.MediaItems.Single());

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("no videos").And.NotContain("Settings");
        viewModel.ShowConfigureFoldersHint.Should().BeFalse();
    }

    [Fact]
    public async Task MediaTypeFilter_Images_IsNotBlamedWhenNsfwModeHidesEveryImage()
    {
        // Images hides no images, so it must not be named; nor may filters
        // that are not active (date at All Time, empty search, favorites off).
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "still.png");
        File.WriteAllText(image, "test");
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { image });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SelectedDateFilter = "All Time";

        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));
        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Images));
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("the NSFW mode")
            .And.NotContain("Show filter")
            .And.NotContain("date filter")
            .And.NotContain("search box")
            .And.NotContain("favorites toggle");
    }

    [Fact]
    public async Task MediaTypeFilter_VideosWithHideNsfw_NamesTheDateWindowThatHidesTheVideos()
    {
        // Hide NSFW never removes a video (videos are never known NSFW), so
        // it must not route the empty state to the drawer branch, which
        // counted every image and blamed every filter.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "new.png"), "test");
        var oldVideo = Path.Combine(galleryPath, "old.mp4");
        File.WriteAllText(oldVideo, "test");
        File.SetCreationTimeUtc(oldVideo, DateTime.UtcNow.AddYears(-1));

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));
        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("No videos match")
            .And.Contain("the date filter ('Last 3 Months')")
            .And.NotContain("NSFW");
    }

    [Fact]
    public async Task ShiftClick_WithAnAnchorTheFilterHid_SelectsTheClickedTile()
    {
        // Click an image, switch to Videos, Shift+click a video: the anchor
        // is no longer in the grid, so SelectRange had no start and selected
        // nothing. A Shift+click without a visible anchor acts as a click.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");
        var video = Path.Combine(galleryPath, "clip.mp4");
        File.WriteAllText(video, "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SelectWithModifiers(viewModel.MediaItems.Single(i => i.IsImage), isShiftPressed: false, isCtrlPressed: false);

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();
        viewModel.SelectWithModifiers(viewModel.MediaItems.Single(), isShiftPressed: true, isCtrlPressed: false);

        viewModel.SelectionCount.Should().Be(1);
        viewModel.MediaItems.Single().IsSelected.Should().BeTrue();
    }

    [Fact]
    public async Task SearchBox_KeepsTheSelectionOfItemsItHidesForAMoment()
    {
        // As on develop: narrowing with the search box and clearing it again
        // must not drop a selection. Only the Show switch deselects the kind
        // it hides.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "alpha.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "beta.png"), "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SelectAllCommand.Execute(null);

        viewModel.SearchText = "alpha";
        await viewModel.WaitForSortingAsync();
        viewModel.SearchText = string.Empty;
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().OnlyContain(i => i.IsSelected);
        viewModel.SelectionCount.Should().Be(2);
    }

    [Fact]
    public async Task ShowAll_DateWindowHidingEverything_NamesTheDateFilterNotSettings()
    {
        // Already wrong on develop, but this PR also reaches it by deleting
        // the last visible tile: the folders are fine, the date window hides
        // every file, and the empty state sent the user to Settings.
        var galleryPath = CreateTempDirectory();
        var oldImage = Path.Combine(galleryPath, "old.png");
        var oldVideo = Path.Combine(galleryPath, "old.mp4");
        File.WriteAllText(oldImage, "test");
        File.WriteAllText(oldVideo, "test");
        File.SetCreationTimeUtc(oldImage, DateTime.UtcNow.AddYears(-1));
        File.SetCreationTimeUtc(oldVideo, DateTime.UtcNow.AddYears(-1));

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Be(
            "1 image and 1 video are hidden by the date filter ('Last 3 Months'). Widen those filters to see them.");
        viewModel.ShowConfigureFoldersHint.Should().BeFalse();
    }

    [Fact]
    public async Task DrawerEmptyState_CountsVideosAsVideos()
    {
        // Show = All, Hide NSFW, and a date window that hides an image and a
        // video: the message must not call the video an image.
        var galleryPath = CreateTempDirectory();
        var oldImage = Path.Combine(galleryPath, "old.png");
        var oldVideo = Path.Combine(galleryPath, "old.mp4");
        File.WriteAllText(oldImage, "test");
        File.WriteAllText(oldVideo, "test");
        File.SetCreationTimeUtc(oldImage, DateTime.UtcNow.AddYears(-1));
        File.SetCreationTimeUtc(oldVideo, DateTime.UtcNow.AddYears(-1));

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));
        await viewModel.WaitForSortingAsync();

        viewModel.NoMediaMessage.Should().StartWith("All 1 image and 1 video are hidden by your current filters")
            .And.Contain("the date filter ('Last 3 Months') and the NSFW mode");
    }

    [Fact]
    public async Task FailedTagQuery_NamesOnlyTheFiltersThatAreOn()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("index locked"));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        viewModel.NoMediaMessage.Should().Contain("so the tag filter is hiding everything").And.NotContain("NSFW");

        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));
        await viewModel.WaitForSortingAsync();
        viewModel.NoMediaMessage.Should().Contain("so the tag filter and the NSFW mode are hiding everything");
    }

    [Fact]
    public async Task FilteredMatchCountText_ChangesOncePerPass_AndOnlyToTheNewCounts()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        var seen = new List<string>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GenerationGalleryViewModel.FilteredMatchCountText))
                seen.Add(viewModel.FilteredMatchCountText);
        };

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();

        seen.Should().Equal("1 video matches");
    }

    [Fact]
    public async Task DeletingTheLastChipMatch_WithABuiltIndex_DoesNotSayBuildTheIndex()
    {
        var galleryPath = CreateTempDirectory();
        var dog = Path.Combine(galleryPath, "dog.png");
        File.WriteAllText(dog, "test");
        File.WriteAllText(Path.Combine(galleryPath, "cat.png"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(2);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { dog });
        mockTagIndex.Setup(t => t.RemoveIndexEntriesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        viewModel.DialogService = mockDialog.Object;
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        await viewModel.DeleteImageCommand.ExecuteAsync(viewModel.MediaItems.Single());

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("No images match your current filters")
            .And.NotContain("build the tag index");
    }

    [Fact]
    public async Task MediaTypeFilter_CountsAsAHidingFilter_AndRevealResetsIt()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "still.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "clip.mp4"), "test");

        var viewModel = CreateGalleryViewModel(galleryPath);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SelectedDateFilter = "All Time";

        viewModel.SetMediaTypeFilterCommand.Execute(nameof(GalleryMediaTypeFilter.Videos));
        await viewModel.WaitForSortingAsync();

        viewModel.HasHiddenTagMatches.Should().BeTrue("the still is hidden");
        viewModel.HiddenTagMatchesText.Should().Contain("the Show filter ('Videos')");
        viewModel.CanRevealHiddenMatches.Should().BeTrue();

        viewModel.RevealHiddenMatchesCommand.Execute(null);
        await viewModel.WaitForSortingAsync();

        viewModel.MediaTypeFilter.Should().Be(GalleryMediaTypeFilter.All);
        viewModel.MediaItems.Should().HaveCount(2);
        viewModel.HasHiddenTagMatches.Should().BeFalse();
    }

    [Fact]
    public async Task WhenSelectAllFavorites_ThenOnlyFavoritesAreSelected()
    {
        var galleryPath = CreateTempDirectory();
        var favImage = Path.Combine(galleryPath, "fav.png");
        var normalImage = Path.Combine(galleryPath, "normal.png");
        File.WriteAllText(favImage, "test");
        File.WriteAllText(normalImage, "test");

        var favoritesService = new ImageFavoritesService();
        await favoritesService.SetFavoriteAsync(favImage, true);

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: favoritesService);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectAllFavoritesCommand.Execute(null);

        viewModel.SelectionCount.Should().Be(1);
        var selectedItem = viewModel.MediaItems.Single(item => item.IsSelected);
        selectedItem.FilePath.Should().Be(favImage);
    }

    [Fact]
    public async Task WhenToggleFavorite_ThenItemFavoriteStateChanges()
    {
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "test.png");
        File.WriteAllText(image, "test");

        var favoritesService = new ImageFavoritesService();

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: favoritesService);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        var item = viewModel.MediaItems[0];
        item.IsFavorite.Should().BeFalse();

        await viewModel.ToggleFavoriteCommand.ExecuteAsync(item);
        item.IsFavorite.Should().BeTrue();

        await viewModel.ToggleFavoriteCommand.ExecuteAsync(item);
        item.IsFavorite.Should().BeFalse();
    }

    [Fact]
    public async Task WhenToggleSelectedFavorites_AllNonFavorites_ThenMarksAllAsFavorites()
    {
        var galleryPath = CreateTempDirectory();
        var image1 = Path.Combine(galleryPath, "a.png");
        var image2 = Path.Combine(galleryPath, "b.png");
        File.WriteAllText(image1, "test");
        File.WriteAllText(image2, "test");

        var favoritesService = new ImageFavoritesService();

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: favoritesService);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        // Select all
        viewModel.SelectAllCommand.Execute(null);
        viewModel.MediaItems.Should().AllSatisfy(item => item.IsFavorite.Should().BeFalse());

        await viewModel.ToggleSelectedFavoritesCommand.ExecuteAsync(null);

        viewModel.MediaItems.Should().AllSatisfy(item => item.IsFavorite.Should().BeTrue());
    }

    [Fact]
    public async Task WhenToggleSelectedFavorites_AllFavorites_ThenUnmarksAll()
    {
        var galleryPath = CreateTempDirectory();
        var image1 = Path.Combine(galleryPath, "a.png");
        var image2 = Path.Combine(galleryPath, "b.png");
        File.WriteAllText(image1, "test");
        File.WriteAllText(image2, "test");

        var favoritesService = new ImageFavoritesService();
        await favoritesService.SetFavoriteAsync(image1, true);
        await favoritesService.SetFavoriteAsync(image2, true);

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: favoritesService);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectAllCommand.Execute(null);
        viewModel.MediaItems.Should().AllSatisfy(item => item.IsFavorite.Should().BeTrue());

        await viewModel.ToggleSelectedFavoritesCommand.ExecuteAsync(null);

        viewModel.MediaItems.Should().AllSatisfy(item => item.IsFavorite.Should().BeFalse());
    }

    [Fact]
    public async Task WhenToggleSelectedFavorites_MixedSelection_ThenUnmarksAll()
    {
        var galleryPath = CreateTempDirectory();
        var favImage = Path.Combine(galleryPath, "fav.png");
        var normalImage = Path.Combine(galleryPath, "normal.png");
        File.WriteAllText(favImage, "test");
        File.WriteAllText(normalImage, "test");

        var favoritesService = new ImageFavoritesService();
        await favoritesService.SetFavoriteAsync(favImage, true);

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: favoritesService);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        // Select all — one favorite + one non-favorite = mixed
        viewModel.SelectAllCommand.Execute(null);

        await viewModel.ToggleSelectedFavoritesCommand.ExecuteAsync(null);

        // Mixed selection should unmark all
        viewModel.MediaItems.Should().AllSatisfy(item => item.IsFavorite.Should().BeFalse());
    }

    [Fact]
    public async Task WhenToggleSelectedFavorites_MixedSelectionClickedTwice_ThenMarksAll()
    {
        var galleryPath = CreateTempDirectory();
        var favImage = Path.Combine(galleryPath, "fav.png");
        var normalImage = Path.Combine(galleryPath, "normal.png");
        File.WriteAllText(favImage, "test");
        File.WriteAllText(normalImage, "test");

        var favoritesService = new ImageFavoritesService();
        await favoritesService.SetFavoriteAsync(favImage, true);

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: favoritesService);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectAllCommand.Execute(null);

        // First click: mixed → unmark all
        await viewModel.ToggleSelectedFavoritesCommand.ExecuteAsync(null);
        viewModel.MediaItems.Should().AllSatisfy(item => item.IsFavorite.Should().BeFalse());

        // Second click: all non-favorite → mark all
        await viewModel.ToggleSelectedFavoritesCommand.ExecuteAsync(null);
        viewModel.MediaItems.Should().AllSatisfy(item => item.IsFavorite.Should().BeTrue());
    }

    [Fact]
    public async Task WhenToggleSelectedFavorites_ButtonTextReflectsState()
    {
        var galleryPath = CreateTempDirectory();
        var image1 = Path.Combine(galleryPath, "a.png");
        var image2 = Path.Combine(galleryPath, "b.png");
        File.WriteAllText(image1, "test");
        File.WriteAllText(image2, "test");

        var favoritesService = new ImageFavoritesService();

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: favoritesService);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectAllCommand.Execute(null);

        // All non-favorites: button should offer to mark
        viewModel.ToggleFavoritesButtonText.Should().Contain("Mark as Favorites");

        // Mark all as favorites
        await viewModel.ToggleSelectedFavoritesCommand.ExecuteAsync(null);

        // All favorites: button should offer to unmark
        viewModel.ToggleFavoritesButtonText.Should().Contain("Unmark");
    }

    [Fact]
    public void LoadMediaAsync_DoesNotRunMediaScanOnCallingThread()
    {
        // Startup regression guard for issue #397: the media scan does synchronous
        // per-file IO and must not run inline on the thread that invokes the
        // command (the UI thread at startup).
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "img.png"), "test");

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };

        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        // The favorites lookup runs once per scanned folder inside the enumeration
        // loop and completes synchronously (like the real service when no
        // .favorites.json exists), so its callback records the scan thread.
        var scanThreadIds = new List<int>();
        var mockFavorites = new Mock<IImageFavoritesService>();
        mockFavorites.Setup(service => service.GetFavoritesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => scanThreadIds.Add(Environment.CurrentManagedThreadId))
            .ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            favoritesService: mockFavorites.Object);

        // Invoke the command from a dedicated non-pool thread standing in for the
        // UI thread, so offloaded thread-pool work can never land back on it.
        var callingThreadId = 0;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                callingThreadId = Environment.CurrentManagedThreadId;
                viewModel.LoadMediaCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("the gallery load must complete");

        failure.Should().BeNull();
        viewModel.MediaItems.Should().ContainSingle();
        scanThreadIds.Should().NotBeEmpty();
        scanThreadIds.Should().NotContain(callingThreadId,
            "the media scan does blocking file IO and must not run on the thread that invoked the command (issue #397)");
    }

    [Fact]
    public async Task BuildTagIndexCommand_UpdatesIndexedCount_AndPopulatesTagCloud()
    {
        var mockSettings = new Mock<IAppSettingsService>();
        var mockEventAggregator = new Mock<IDatasetEventAggregator>();
        var mockDatasetState = new Mock<IDatasetState>();
        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.BuildIndexAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TagIndexBuildResult(Indexed: 2, Skipped: 0, Failed: 0, NsfwCount: 0));
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(2);
        mockTagIndex.Setup(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new TagFrequency("dog", 2) });
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object, mockEventAggregator.Object, mockDatasetState.Object, null,
            tagIndexService: mockTagIndex.Object);

        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        // The build ends by starting a filter pass it does not await; its publish re-emits TagCloud.
        await viewModel.WaitForSortingAsync();

        viewModel.IndexedImageCount.Should().Be(2);
        viewModel.TagCloud.Should().ContainSingle(t => t.Name == "dog" && t.Count == 2);
    }

    [Fact]
    public void ToggleAdvancedSearchCommand_TogglesIsAdvancedSearchOpen()
    {
        var mockSettings = new Mock<IAppSettingsService>();
        var mockEventAggregator = new Mock<IDatasetEventAggregator>();
        var mockDatasetState = new Mock<IDatasetState>();
        var viewModel = new GenerationGalleryViewModel(mockSettings.Object, mockEventAggregator.Object, mockDatasetState.Object, null);

        viewModel.IsAdvancedSearchOpen.Should().BeFalse();
        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        viewModel.IsAdvancedSearchOpen.Should().BeTrue();
        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        viewModel.IsAdvancedSearchOpen.Should().BeFalse();
    }

    [Fact]
    public void ToggleTagFilterCommand_AddsThenRemovesTag_AndTracksHasActiveTagFilters()
    {
        var mockSettings = new Mock<IAppSettingsService>();
        var mockEventAggregator = new Mock<IDatasetEventAggregator>();
        var mockDatasetState = new Mock<IDatasetState>();
        var viewModel = new GenerationGalleryViewModel(mockSettings.Object, mockEventAggregator.Object, mockDatasetState.Object, null);

        viewModel.HasActiveTagFilters.Should().BeFalse();
        viewModel.ToggleTagFilterCommand.Execute("dog");
        viewModel.ActiveTagFilters.Should().Contain("dog");
        viewModel.HasActiveTagFilters.Should().BeTrue();

        viewModel.ToggleTagFilterCommand.Execute("dog");
        viewModel.ActiveTagFilters.Should().NotContain("dog");
        viewModel.HasActiveTagFilters.Should().BeFalse();
    }

    [Fact]
    public async Task ApplySortingAndGrouping_WithActiveTagFilter_RestrictsToSearchAsyncResults()
    {
        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(s => s.GetSettingsAsync()).ReturnsAsync(new AppSettings
        {
            ImageGalleries = { new ImageGallery { FolderPath = Path.GetTempPath(), IsEnabled = true } }
        });
        var mockEventAggregator = new Mock<IDatasetEventAggregator>();
        var mockDatasetState = new Mock<IDatasetState>();
        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>()); // no file matches "dog" in this fixture

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object, mockEventAggregator.Object, mockDatasetState.Object, null,
            tagIndexService: mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().BeEmpty();
        mockTagIndex.Verify(t => t.SearchAsync(
            It.Is<IReadOnlyList<string>>(tags => tags.Contains("dog")),
            NsfwFilterMode.ShowAll,
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task BuildTagIndexCommand_ReAppliesActiveFilters_SoNewlyIndexedImagesAppear()
    {
        // The first-run dead end: a user opens Advanced Search and picks a
        // filter before anything is indexed, so nothing matches and the grid
        // empties. Clicking "Build Tag Index" is the obvious way out — but it
        // only works if the build re-runs the filter pipeline afterwards.
        // Without that the grid stays empty and the only escape is toggling
        // some unrelated filter.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");
        File.WriteAllText(Path.Combine(galleryPath, "b.png"), "test");

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };
        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        // The fixture's index starts empty and is filled by the build, so
        // SearchAsync genuinely changes its answer across the two passes.
        IReadOnlyList<string> indexedPaths = Array.Empty<string>();
        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => indexedPaths.Count);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new TagFrequency("dog", 2) });
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => indexedPaths);
        mockTagIndex.Setup(t => t.BuildIndexAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .Callback(() => indexedPaths = Directory.GetFiles(galleryPath))
            .ReturnsAsync(new TagIndexBuildResult(Indexed: 2, Skipped: 0, Failed: 0, NsfwCount: 0));

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.MediaItems.Should().HaveCount(2);

        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.Should().BeEmpty("nothing is indexed yet, so the tag matches no file");

        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().HaveCount(2,
            "the freshly indexed files satisfy the active filter and must reappear without the user toggling anything else");
    }

    [Fact]
    public void SetNsfwFilter_CountsAsAnActiveFilter_AndClearTagFiltersResetsIt()
    {
        // HasActiveTagFilters drives the active-filter strip, which carries
        // the only "Clear filters" affordance. The NSFW mode filters on its
        // own, with no tag selected, so it has to count — otherwise the
        // gallery is visibly filtered with nothing on screen saying so.
        var viewModel = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null);

        var hasActiveFiltersNotifications = 0;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GenerationGalleryViewModel.HasActiveTagFilters))
                Interlocked.Increment(ref hasActiveFiltersNotifications);
        };

        viewModel.HasActiveTagFilters.Should().BeFalse();
        viewModel.ActiveTagFilters.Should().BeEmpty();

        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));

        viewModel.NsfwFilter.Should().Be(NsfwFilterMode.HideNsfw);
        viewModel.IsNsfwFilterHideNsfw.Should().BeTrue();
        viewModel.HasActiveTagFilters.Should().BeTrue("the NSFW mode alone narrows the gallery");
        Volatile.Read(ref hasActiveFiltersNotifications).Should().BeGreaterThan(0,
            "the strip only appears if the change is actually notified");

        viewModel.ClearTagFiltersCommand.Execute(null);

        viewModel.NsfwFilter.Should().Be(NsfwFilterMode.ShowAll, "'Clear filters' has to clear all of them");
        viewModel.IsNsfwFilterShowAll.Should().BeTrue();
        viewModel.IsNsfwFilterHideNsfw.Should().BeFalse();
        viewModel.HasActiveTagFilters.Should().BeFalse();
    }

    [Fact]
    public async Task WhenFiltersMatchNothing_ThenEmptyStateBlamesTheFilters_NotTheFolderConfiguration()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };
        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.MediaItems.Should().ContainSingle();

        // Hide NSFW works on the KNOWN-NSFW set. With nothing indexed that
        // set is empty, so nothing is hidden — an unindexed file is "not
        // known NSFW", not "excluded from the universe" (blanking the whole
        // gallery here was a bug).
        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.Should().ContainSingle("Hide NSFW must not hide images that were never indexed");

        // NSFW-only inverts that: only known-NSFW files match, and nothing is
        // known — the grid empties, and the message must blame the filter,
        // not the folder configuration.
        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.NsfwOnly));
        await viewModel.WaitForSortingAsync();

        viewModel.HasNoMedia.Should().BeTrue();
        viewModel.NoMediaMessage.Should().Contain("filters");
        viewModel.NoMediaMessage.Should().NotContain("Settings");

        viewModel.ClearTagFiltersCommand.Execute(null);
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().ContainSingle();
        viewModel.NoMediaMessage.Should().Contain("Settings",
            "with no filter active the empty state goes back to the folder-configuration guidance");
    }

    [Fact]
    public async Task LoadMediaAsync_WithNothingIndexed_SkipsTheTileHydrationQuery()
    {
        // A user who has never clicked "Build Tag Index" must pay nothing for
        // this feature on every gallery load: with an empty index the lookup
        // can only come back empty, so it should not run at all.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };
        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.IndexedImageCount.Should().Be(0);
        mockTagIndex.Verify(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Once,
            "the status pill still needs the count refresh");
        mockTagIndex.Verify(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LoadMediaAsync_WithAnIndexedGallery_StillHydratesTileTagData()
    {
        // The other half of the gate: skipping when nothing is indexed must
        // not turn into skipping when something is.
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "a.png");
        File.WriteAllText(image, "test");

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };
        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFullPath(image)] = new ImageTagLookup(IsNsfw: true, Tags: ["dog", "outdoor"]),
            });

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        // With a non-empty index the load re-runs the filter pass without awaiting it; its publish replaces MediaItems.
        await viewModel.WaitForSortingAsync();

        mockTagIndex.Verify(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        var item = viewModel.MediaItems.Single();
        item.IsNsfw.Should().BeTrue();
        item.Tags.Should().BeEquivalentTo(new[] { "dog", "outdoor" });
    }

    [Fact]
    public void IsTaggingAvailable_ReflectsWhetherATagIndexServiceExists()
    {
        // Issue #489: the view binds every tagging affordance's visibility to
        // this single gate, so a configuration without the service shows no
        // tagging UI instead of clickable buttons that silently do nothing.
        var without = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null);
        without.IsTaggingAvailable.Should().BeFalse();

        var with = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: new Mock<ITagIndexService>().Object);
        with.IsTaggingAvailable.Should().BeTrue();
    }

    [Fact]
    public async Task LoadMediaAsync_NeverSeedsAnNsfwModeFromSettings()
    {
        // Regression guard for a removed behavior: an earlier iteration
        // seeded the drawer's NSFW mode from AppSettings.ShowNsfw (off by
        // default). In real use that silently opened every gallery in Hide
        // NSFW mode, and because the tagger rates much ordinary content
        // "sensitive", a tag filter matching thousands of images showed a
        // fraction of them with nothing on screen explaining why. The NSFW
        // mode is opt-in, per session, full stop.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }],
            ShowNsfw = false,
        };
        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        var viewModel = new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: new Mock<ITagIndexService>().Object);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        await viewModel.WaitForSortingAsync();

        viewModel.NsfwFilter.Should().Be(NsfwFilterMode.ShowAll);
        viewModel.HasActiveTagFilters.Should().BeFalse();
        viewModel.MediaItems.Should().ContainSingle("no invisible filter may hide gallery content");
    }

    [Fact]
    public async Task WhenTagMatchesAreHiddenByTheDateFilter_TheEmptyStateNamesTheCulprit()
    {
        // Field-diagnosed: 331 images matched the tag, the grid showed zero,
        // and nothing on screen said why — the default "Last 3 Months" date
        // window was quietly excluding every match (a partially built index
        // covers the oldest files first, exactly what a recent-only window
        // hides). The empty state must name the culprit and the fix.
        var galleryPath = CreateTempDirectory();
        var oldImage = Path.Combine(galleryPath, "old.png");
        File.WriteAllText(oldImage, "test");
        File.SetCreationTimeUtc(oldImage, DateTime.UtcNow.AddYears(-1));

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { oldImage });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectedDateFilter.Should().Be("Last 3 Months", "precondition: the default window hides year-old files");

        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().BeEmpty();
        viewModel.NoMediaMessage.Should().Contain("date filter")
            .And.Contain("Last 3 Months")
            .And.Contain("All Time", "the message must hand the user the fix, not just the diagnosis");

        // The drawer's own indicator carries the same diagnosis…
        viewModel.HasHiddenTagMatches.Should().BeTrue();
        viewModel.HiddenTagMatchesText.Should().Contain("Last 3 Months").And.Contain("hidden");

        // …and its one-click fix widens the toolbar filters.
        viewModel.RevealHiddenMatchesCommand.Execute(null);
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.Should().ContainSingle("widening the window reveals the match, proving the diagnosis");
        viewModel.HasHiddenTagMatches.Should().BeFalse();
        viewModel.ActiveTagFilters.Should().ContainSingle("the drawer's own filters must survive the reveal");
    }

    [Fact]
    public async Task HiddenIndicator_AppearsWheneverAnyFilterHidesImages()
    {
        // User requirement, verbatim: "I want a warning whenever something is
        // hidden." Not just toolbar-vs-tag interactions — Hide NSFW on its
        // own, with All Time and no chips, must announce what it swallowed.
        var galleryPath = CreateTempDirectory();
        var sfwImage = Path.Combine(galleryPath, "sfw.png");
        var nsfwImage = Path.Combine(galleryPath, "nsfw.png");
        File.WriteAllText(sfwImage, "test");
        File.WriteAllText(nsfwImage, "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(2);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { nsfwImage });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.SelectedDateFilter = "All Time";
        await viewModel.WaitForSortingAsync();
        viewModel.HasHiddenTagMatches.Should().BeFalse("nothing narrows the gallery yet");

        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Should().ContainSingle();
        viewModel.HasHiddenTagMatches.Should().BeTrue("Hide NSFW swallowed an image and must say so");
        // Counter-less by design (user feedback: baseline-minus-shown counts
        // read as nonsense — NSFW only showed a HIGHER number than Show all).
        // The warning names only the filters actually narrowing the view.
        viewModel.HiddenTagMatchesText.Should().Contain("NSFW mode")
            .And.NotContain("date filter", "All Time is not narrowing anything")
            .And.NotContainAny("0", "1", "2", "3", "4", "5", "6", "7", "8", "9");
        viewModel.CanRevealHiddenMatches.Should().BeFalse(
            "the widen-filters button never touches the NSFW mode, so it would be a no-op here");
    }

    [Fact]
    public async Task HiddenIndicator_AppearsForTheDateWindowAlone_WithoutAnyDrawerFilter()
    {
        // The other half of "whenever something is hidden": a time constraint
        // with Show all and no chips still hides files — say so.
        var galleryPath = CreateTempDirectory();
        var oldImage = Path.Combine(galleryPath, "old.png");
        var newImage = Path.Combine(galleryPath, "new.png");
        File.WriteAllText(oldImage, "test");
        File.WriteAllText(newImage, "test");
        File.SetCreationTimeUtc(oldImage, DateTime.UtcNow.AddYears(-1));

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        await viewModel.WaitForSortingAsync();

        viewModel.SelectedDateFilter.Should().Be("Last 3 Months");
        viewModel.MediaItems.Should().ContainSingle("the year-old file is outside the window");
        viewModel.HasHiddenTagMatches.Should().BeTrue();
        viewModel.HiddenTagMatchesText.Should().Contain("Last 3 Months");
        viewModel.CanRevealHiddenMatches.Should().BeTrue("the date window is a toolbar filter the button can widen");

        viewModel.SelectedDateFilter = "All Time";
        await viewModel.WaitForSortingAsync();
        viewModel.HasHiddenTagMatches.Should().BeFalse("nothing is hidden any more");
    }

    [Fact]
    public async Task TagCloudChips_ShowScopedCounts_WhenTheDateFilterHidesCarriers()
    {
        // "1girl (55)" clicking into an empty grid was a lie: the chip count
        // was gallery-global while the default date window hid every carrier.
        // Chips now show "in scope / total" whenever the two differ.
        var galleryPath = CreateTempDirectory();
        var oldImage = Path.Combine(galleryPath, "old.png");
        var newImage = Path.Combine(galleryPath, "new.png");
        File.WriteAllText(oldImage, "test");
        File.WriteAllText(newImage, "test");
        File.SetCreationTimeUtc(oldImage, DateTime.UtcNow.AddYears(-1));

        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(2, 0, 0, 0));
        mockTagIndex.Setup(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new TagFrequency("dog", 2) });
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFullPath(oldImage)] = new ImageTagLookup(IsNsfw: false, Tags: ["dog"]),
                [Path.GetFullPath(newImage)] = new ImageTagLookup(IsNsfw: false, Tags: ["dog"]),
            });
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { oldImage, newImage });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        await viewModel.WaitForSortingAsync();

        viewModel.SelectedDateFilter.Should().Be("Last 3 Months", "precondition: the default window hides the old file");
        var chip = viewModel.TagCloud.Single(t => t.Name == "dog");
        chip.Count.Should().Be(2);
        chip.ScopedCount.Should().Be(1, "only the recent file falls inside the date window");
        chip.DisplayText.Should().Be("dog (1/2)");

        viewModel.SelectedDateFilter = "All Time";
        await viewModel.WaitForSortingAsync();

        chip.ScopedCount.Should().Be(2);
        chip.DisplayText.Should().Be("dog (2)", "the split disappears when it carries no information");
    }

    [Fact]
    public async Task TagCloud_ASlowRefreshFromBeforeABuild_DoesNotReplaceTheNewerCloud()
    {
        // #686: opening the drawer starts a tag-cloud refresh without waiting
        // for it. If a build finishes and refreshes the cloud first, the
        // drawer's older refresh must not put the pre-build cloud back.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var slowCloud = new TaskCompletionSource<IReadOnlyList<TagFrequency>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCloudAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        mockTagIndex.SetupSequence(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => FirstCallGets(slowCloud, slowCloudAsked))
            .ReturnsAsync(new[] { new TagFrequency("dog", 1) });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        var staleRefresh = viewModel.WaitForTagCloudRefreshAsync();
        await slowCloudAsked.Task.WaitAsync(SlowCallTimeout);

        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        // The build ends by starting a filter pass it does not await; its publish re-emits TagCloud.
        await viewModel.WaitForSortingAsync();
        viewModel.TagCloud.Select(t => t.Name).Should().Equal("dog");

        slowCloud.SetResult(new[] { new TagFrequency("cat", 1) });
        await staleRefresh;

        viewModel.TagCloud.Select(t => t.Name).Should().Equal(new[] { "dog" },
            "the build's newer cloud must survive the drawer's older refresh finishing last");
    }

    [Fact]
    public async Task TagCloud_ANewerRefreshThatFails_DoesNotThrowAwayAnOlderOneThatWorked()
    {
        // #686 review: only a refresh that loaded a cloud may replace the
        // one shown. The drawer's slow refresh read the index fine; the
        // build's later refresh failed. The drawer must show the good cloud.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var slowCloud = new TaskCompletionSource<IReadOnlyList<TagFrequency>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCloudAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        mockTagIndex.SetupSequence(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => FirstCallGets(slowCloud, slowCloudAsked))
            .ThrowsAsync(new InvalidOperationException("index locked"));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        var slowRefresh = viewModel.WaitForTagCloudRefreshAsync();
        await slowCloudAsked.Task.WaitAsync(SlowCallTimeout);
        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        // The build ends by starting a filter pass it does not await; its publish re-emits TagCloud.
        await viewModel.WaitForSortingAsync();

        slowCloud.SetResult(new[] { new TagFrequency("dog", 1) });
        await slowRefresh;

        viewModel.TagCloud.Select(t => t.Name).Should().Equal(new[] { "dog" },
            "the older refresh read the index fine and nothing newer replaced it");
    }

    [Fact]
    public async Task TagCloud_AnOlderRefreshThatWorks_KeepsTheNewerOnesFailureMessage()
    {
        // #686 review: the drawer is opened (slow refresh), closed and opened
        // again (that refresh fails). The slow one then loads a cloud. It is
        // shown, but the status must still say the newest query failed.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var slowCloud = new TaskCompletionSource<IReadOnlyList<TagFrequency>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCloudAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        mockTagIndex.SetupSequence(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() => FirstCallGets(slowCloud, slowCloudAsked))
            .ThrowsAsync(new InvalidOperationException("index locked"));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        // With a non-empty index the load re-runs the filter pass without awaiting it; its publish re-emits TagCloud.
        await viewModel.WaitForSortingAsync();

        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        var slowRefresh = viewModel.WaitForTagCloudRefreshAsync();
        await slowCloudAsked.Task.WaitAsync(SlowCallTimeout);
        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        await viewModel.WaitForTagCloudRefreshAsync();
        viewModel.StatusMessage.Should().Contain("Tag cloud unavailable", "precondition: the newer refresh failed");

        slowCloud.SetResult(new[] { new TagFrequency("dog", 1) });
        await slowRefresh;

        viewModel.TagCloud.Select(t => t.Name).Should().Equal("dog");
        viewModel.StatusMessage.Should().Contain("Tag cloud unavailable",
            "the newest query failed, and the older cloud must not hide that");
    }

    [Fact]
    public async Task TagCloud_ItsFailureMessageClearsOnceARefreshWorks()
    {
        // #686 review: "Tag cloud unavailable" stayed after the drawer was
        // reopened and the cloud loaded fine.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        mockTagIndex.SetupSequence(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("index locked"))
            .ReturnsAsync(new[] { new TagFrequency("dog", 1) });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        // With a non-empty index the load re-runs the filter pass without awaiting it; its publish re-emits TagCloud.
        await viewModel.WaitForSortingAsync();

        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        await viewModel.WaitForTagCloudRefreshAsync();
        viewModel.StatusMessage.Should().Contain("Tag cloud unavailable", "precondition: the first refresh failed");

        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        viewModel.ToggleAdvancedSearchCommand.Execute(null);
        await viewModel.WaitForTagCloudRefreshAsync();

        viewModel.TagCloud.Select(t => t.Name).Should().Equal("dog");
        viewModel.StatusMessage.Should().BeNull("the cloud loaded, so the failure text no longer applies");
    }

    [Fact]
    public async Task TagSearchMemo_ASlowLookupFromBeforeARebuild_IsNotReusedAfterIt()
    {
        // #686: a pass whose tag-index lookup was still running when a build
        // changed the index must not leave its pre-build answer in the memo.
        // Order: the Hide NSFW pass asks which files are NSFW and waits; a
        // build finishes and its pass gets the new answer; the slow lookup
        // then returns the old answer; a later pass with the same filters
        // (a sort change) must use the new answer, not the old one.
        var galleryPath = CreateTempDirectory();
        var first = Path.Combine(galleryPath, "a.png");
        var second = Path.Combine(galleryPath, "b.png");
        File.WriteAllText(first, "test");
        File.WriteAllText(second, "test");

        var slowLookup = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowLookupAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(2, 0, 0, 0));
        mockTagIndex.SetupSequence(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .Returns(() => FirstCallGets(slowLookup, slowLookupAsked))
            .ReturnsAsync(new[] { second })
            .ReturnsAsync(new[] { second });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.SelectedDateFilter = "All Time";
        await viewModel.WaitForSortingAsync();

        viewModel.SetNsfwFilterCommand.Execute(nameof(NsfwFilterMode.HideNsfw));
        var stalePass = viewModel.WaitForSortingAsync();
        await slowLookupAsked.Task.WaitAsync(SlowCallTimeout);

        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.Select(i => Path.GetFileName(i.FilePath)).Should().Equal("a.png");

        slowLookup.SetResult(new[] { first });
        await stalePass;

        viewModel.SelectedSortOption = "Name";
        await viewModel.WaitForSortingAsync();

        viewModel.MediaItems.Select(i => Path.GetFileName(i.FilePath)).Should().Equal(new[] { "a.png" },
            "after the build only b.png is NSFW; the old answer (a.png) must not come back from the memo");

        // Nor may the slow lookup's stale memo push out the build pass's current one: the sort change
        // reuses that one instead of querying again.
        mockTagIndex.Verify(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task TagCloud_DropsChipsTheCurrentViewCannotServe_UnlessTheyAreActive()
    {
        // User request: a "tag (0/400)" chip only ever clicks into an empty
        // grid — drop it from the cloud instead of displaying it. Active
        // chips survive regardless, or a narrowed view would strand them
        // with no way to deselect.
        var galleryPath = CreateTempDirectory();
        var oldImage = Path.Combine(galleryPath, "old.png");
        var newImage = Path.Combine(galleryPath, "new.png");
        File.WriteAllText(oldImage, "test");
        File.WriteAllText(newImage, "test");
        File.SetCreationTimeUtc(oldImage, DateTime.UtcNow.AddYears(-1));

        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(2, 0, 0, 0));
        mockTagIndex.Setup(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new TagFrequency("dog", 1), new TagFrequency("cat", 1) });
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFullPath(oldImage)] = new ImageTagLookup(IsNsfw: false, Tags: ["dog"]),
                [Path.GetFullPath(newImage)] = new ImageTagLookup(IsNsfw: false, Tags: ["cat"]),
            });
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { oldImage });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        await viewModel.WaitForSortingAsync();

        viewModel.SelectedDateFilter.Should().Be("Last 3 Months", "precondition: the default window hides the old file");
        viewModel.TagCloud.Select(t => t.Name).Should().BeEquivalentTo(new[] { "cat" },
            "'dog' lives only on the year-old file — zero in scope, so its chip is dropped");

        // A chip can be active while zero-scoped (activated before the view
        // narrowed) — it must stay visible so it can be deselected.
        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        viewModel.TagCloud.Single(t => t.Name == "dog").DisplayText.Should().Be("dog (0/1)");

        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        viewModel.TagCloud.Select(t => t.Name).Should().BeEquivalentTo(new[] { "cat" },
            "deactivating the zero-scoped chip drops it again");

        viewModel.SelectedDateFilter = "All Time";
        await viewModel.WaitForSortingAsync();
        viewModel.TagCloud.Select(t => t.Name).Should().BeEquivalentTo(new[] { "cat", "dog" },
            "widening the window brings every chip back");
    }

    [Fact]
    public async Task RebuildTagIndexCommand_ClearsTheIndex_ThenRunsAFullBuild()
    {
        // The incremental build skips unchanged files forever, so a row
        // written by an older build (different tagger/threshold, or simply
        // bad) is sticky — Rebuild is the escape hatch: wipe, then re-tag.
        var galleryPath = CreateTempDirectory();
        var image = Path.Combine(galleryPath, "a.png");
        File.WriteAllText(image, "test");

        var calls = new List<string>();
        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        mockTagIndex.Setup(t => t.RemoveIndexEntriesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("remove"))
            .ReturnsAsync(1);
        mockTagIndex.Setup(t => t.BuildIndexAsync(
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("build"))
            .ReturnsAsync(new TagIndexBuildResult(1, 0, 0, 0));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        await viewModel.RebuildTagIndexCommand.ExecuteAsync(null);

        calls.Should().Equal("remove", "build");
        mockTagIndex.Verify(t => t.RemoveIndexEntriesAsync(
            It.Is<IReadOnlyList<string>>(p => p.Contains(image)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RebuildTagIndexCommand_WhenTheWipeFails_DoesNotBuildOnTopOfStaleRows()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        mockTagIndex.Setup(t => t.RemoveIndexEntriesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLite Error 5: 'database is locked'."));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        await viewModel.RebuildTagIndexCommand.ExecuteAsync(null);

        mockTagIndex.Verify(t => t.BuildIndexAsync(
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()), Times.Never);
        viewModel.StatusMessage.Should().NotBeNullOrEmpty("the user must learn the rebuild did not happen");
    }

    [Fact]
    public async Task BuildTagIndexCommand_CompletesItsTrackedTask_InTheUnifiedConsole()
    {
        // Issue #488: the ~30-second model download was already visible in
        // the Unified Console but the potentially far longer index build was
        // not. The build registers a tracked task and finishes it with the
        // same summary the gallery shows.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var tracker = new TaskTracker(new Mock<IUnifiedLogger>().Object);
        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(Indexed: 1, Skipped: 0, Failed: 0, NsfwCount: 0));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object, tracker);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);

        var tracked = tracker.AllTasks.Should().ContainSingle(t => t.Name == "Building tag index").Subject;
        tracked.Status.Should().Be(TrackedTaskStatus.Completed);
        tracked.StatusText.Should().Be(viewModel.StatusMessage,
            "the console shows the same summary as the gallery");
    }

    [Fact]
    public async Task BuildTagIndexCommand_CanBeCancelledFromTheUnifiedConsole()
    {
        // The tracker is handed the same CancellationTokenSource as the
        // toolbar Cancel button, so the console's per-task Cancel stops a
        // build started from the gallery.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var tracker = new TaskTracker(new Mock<IUnifiedLogger>().Object);

        var buildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        mockTagIndex.Setup(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TagFrequency>());
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.BuildIndexAsync(
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .Returns(async (IReadOnlyList<string> _, IProgress<TagIndexBuildProgress> _, CancellationToken ct) =>
            {
                buildStarted.TrySetResult();
                // Ends only through cancellation — exactly the long build the
                // console needs to be able to stop.
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new TagIndexBuildResult(0, 0, 0, 0);
            });

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object, tracker);

        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        var buildTask = viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        await buildStarted.Task;

        var tracked = tracker.AllTasks.Should().ContainSingle(t => t.Name == "Building tag index").Subject;
        tracked.Status.Should().Be(TrackedTaskStatus.Running);

        tracker.CancelTask(tracked.TaskId);
        await buildTask;

        viewModel.StatusMessage.Should().Contain("cancelled");
        viewModel.IsIndexingTagIndex.Should().BeFalse();
        tracked.IsTerminal.Should().BeTrue();
    }

    [Fact]
    public async Task TagCloudSearchText_FiltersTheVisibleChips_WithoutTouchingActiveFilters()
    {
        // A fully indexed gallery fills the cloud's 200-chip budget with booru
        // tags — the filter box narrows what is SHOWN, case-insensitively,
        // and must never alter which filters are ACTIVE.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        mockTagIndex.Setup(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new TagFrequency("dog", 3), new TagFrequency("door", 2), new TagFrequency("cat", 1) });
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        // The build ends by starting a filter pass it does not await; its publish re-emits TagCloud, so
        // reading the cloud before that pass ends could catch it half-replaced (seen locally, 1 run in 8).
        await viewModel.WaitForSortingAsync();

        viewModel.TagCloud.Should().HaveCount(3, "no filter shows the whole cloud");

        // Toggling a chip kicks off an async filter pass whose publish step
        // re-emits the cloud — await it, or the assertions below enumerate
        // TagCloud while the pass is replacing it.
        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        viewModel.TagCloudSearchText = "do";

        viewModel.TagCloud.Select(t => t.Name).Should().BeEquivalentTo(new[] { "dog", "door" });
        viewModel.ActiveTagFilters.Should().ContainSingle().Which.Should().Be("dog",
            "the box filters the display, not the active filter set");
        viewModel.TagCloudHeader.Should().Contain("3 tags",
            "the header describes the index and must not shrink while typing");

        viewModel.TagCloudSearchText = "DOOR";
        viewModel.TagCloud.Select(t => t.Name).Should().BeEquivalentTo(new[] { "door" }, "matching is case-insensitive");

        // Deactivate "dog" while the filter hides its chip, then clear the
        // filter: the chip must come back with its CURRENT state, not the
        // state it had when it was hidden.
        viewModel.ToggleTagFilterCommand.Execute("dog");
        await viewModel.WaitForSortingAsync();
        viewModel.TagCloudSearchText = null;

        viewModel.TagCloud.Should().HaveCount(3);
        viewModel.TagCloud.Single(t => t.Name == "dog").IsActive.Should().BeFalse(
            "chips hidden by the display filter stay in sync with the active filter set");
    }

    // ---- Final-review fixes: threading, resilience, feedback, cancellation ----

    [Fact]
    public void BuildTagIndexCommand_DoesNotRunTheIndexBuildOnTheCallingThread()
    {
        // Same bug class as issue #397, which LoadMediaAsync already guards
        // against a few lines away: BuildIndexAsync decodes every image,
        // allocates a width*height*4 buffer per file, stats files and runs
        // SQLite queries that complete synchronously. None of that yields, so
        // running it inline freezes the window for the whole build.
        var buildThreadIds = new List<int>();
        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        mockTagIndex.Setup(t => t.BuildIndexAsync(
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .Callback(() => buildThreadIds.Add(Environment.CurrentManagedThreadId))
            .ReturnsAsync(new TagIndexBuildResult(1, 0, 0, 0));

        var viewModel = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        var callingThreadId = RunOnDedicatedThread(
            null,
            () => viewModel.BuildTagIndexCommand.ExecuteAsync(null).GetAwaiter().GetResult());

        buildThreadIds.Should().NotBeEmpty();
        buildThreadIds.Should().NotContain(callingThreadId,
            "the index build does blocking image decoding and DB IO and must not run on the thread that invoked the command (issue #397)");
    }

    [Fact]
    public void BuildTagIndexCommand_RoutesProgressBackThroughTheCapturedSynchronizationContext()
    {
        // Offloading the build (test above) is only safe because the
        // Progress<T> is still constructed on the UI thread, so its callbacks
        // — which write BusyMessage, a bound property — go back through the
        // captured context instead of firing on the pool thread that reported
        // them. Verified rather than assumed.
        var uiContext = new RecordingSynchronizationContext();
        var postsDuringReport = 0;
        var reportingThreadId = 0;
        var busyMessageAtReport = (string?)null;

        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        var viewModel = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        mockTagIndex.Setup(t => t.BuildIndexAsync(
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, IProgress<TagIndexBuildProgress>?, CancellationToken>((_, progress, _) =>
            {
                reportingThreadId = Environment.CurrentManagedThreadId;
                var before = uiContext.PostCount;
                progress!.Report(new TagIndexBuildProgress(3, 10, "C:\\g\\img.png"));
                postsDuringReport = uiContext.PostCount - before;
                busyMessageAtReport = viewModel.BusyMessage;
            })
            .ReturnsAsync(new TagIndexBuildResult(1, 0, 0, 0));

        var uiThreadId = RunOnDedicatedThread(
            uiContext,
            () => viewModel.BuildTagIndexCommand.ExecuteAsync(null).GetAwaiter().GetResult());

        reportingThreadId.Should().NotBe(uiThreadId,
            "the report has to come off the pool thread for the marshalling to matter");
        postsDuringReport.Should().BeGreaterThan(0,
            "Progress<T> must hand the callback to the synchronization context it captured on the UI thread");
        busyMessageAtReport.Should().Contain("3", "the recording context runs the callback inline, so the message is already applied");
    }

    [Fact]
    public void BuildTagIndexCommand_ShowsTheDownloadPhaseText_InsteadOfAFrozenFileCounter()
    {
        // The model download is a phase, not a file, and it runs for minutes
        // before a single image is touched. A handler that only asked whether
        // CurrentFile was null sat on "Indexing images… 0/N" the whole time —
        // actively misleading at the one moment the user is most likely to
        // think the app has hung.
        var uiContext = new RecordingSynchronizationContext();
        var messages = new List<string?>();

        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(1, 0, 0, 0));
        var viewModel = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        mockTagIndex.Setup(t => t.BuildIndexAsync(
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, IProgress<TagIndexBuildProgress>?, CancellationToken>((_, progress, _) =>
            {
                // The recording context runs each callback inline, so
                // BusyMessage is already applied when Report returns.
                progress!.Report(new TagIndexBuildProgress(0, 12, null, "Downloading tagger model…"));
                messages.Add(viewModel.BusyMessage);
                progress.Report(new TagIndexBuildProgress(4, 12, "C:\\g\\img.png"));
                messages.Add(viewModel.BusyMessage);
                progress.Report(new TagIndexBuildProgress(12, 12, null));
                messages.Add(viewModel.BusyMessage);
            })
            .ReturnsAsync(new TagIndexBuildResult(1, 0, 0, 0));

        RunOnDedicatedThread(uiContext, () => viewModel.BuildTagIndexCommand.ExecuteAsync(null).GetAwaiter().GetResult());

        messages.Should().HaveCount(3);
        messages[0].Should().Be("Downloading tagger model…", "phase text is displayed verbatim");
        messages[1].Should().Contain("4").And.Contain("12");
        messages[2].Should().Be("Finalizing index…");
    }

    [Fact]
    public async Task LoadMediaCommand_WhenTheIndexedCountQueryThrows_StillLoadsTheGallery()
    {
        // DatabaseRecoveryService can stamp a migration as applied without
        // creating its tables when the DB is locked at startup — permanently,
        // because later startups then see nothing pending. That surfaces here
        // as "no such table". RunBusyAsync does not catch, so an escape is an
        // unhandled exception in Avalonia's dispatcher loop.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLite Error 1: 'no such table: ImageMediaTagIndexes'."));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);

        var act = async () => await viewModel.LoadMediaCommand.ExecuteAsync(null);

        await act.Should().NotThrowAsync("a broken tag index must cost the user their tag data, not the gallery");
        viewModel.MediaItems.Should().ContainSingle();
        viewModel.IndexedImageCount.Should().Be(0, "the count keeps its prior value when the query fails");
    }

    [Fact]
    public async Task LoadMediaCommand_WhenTheTileTagLookupThrows_StillLoadsTheGallery()
    {
        // The other unguarded call on the same path: the count query can
        // succeed against a half-migrated schema and the hydration join still
        // blow up.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(7);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLite Error 1: 'no such table: ImageMediaTagAssignments'."));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);

        var act = async () => await viewModel.LoadMediaCommand.ExecuteAsync(null);

        await act.Should().NotThrowAsync();
        viewModel.MediaItems.Should().ContainSingle();
        viewModel.MediaItems.Single().Tags.Should().BeEmpty("the tiles simply have no tag data to show");
    }

    [Fact]
    public async Task ApplySortingAndGrouping_WhenTagSearchThrows_FailsClosedWithAStatusMessage()
    {
        // This one runs from property setters and fire-and-forget
        // continuations, so a fault does not even have a command to surface
        // through. It must not crash — but it must not fail OPEN either: a
        // content filter the user believes is active silently showing
        // everything (e.g. NSFW images during screen-sharing) is worse than
        // an empty grid. The pipeline hides results and says why.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.SearchAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<NsfwFilterMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLite Error 1: 'no such table: ImageMediaTagIndexes'."));

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.ToggleTagFilterCommand.Execute("dog");
        var act = async () => await viewModel.WaitForSortingAsync();

        await act.Should().NotThrowAsync();
        viewModel.MediaItems.Should().BeEmpty("a filter that cannot be resolved fails closed rather than showing unfiltered results");
        viewModel.StatusMessage.Should().NotBeNullOrEmpty("the user must be told the filter is unavailable");
    }

    [Fact]
    public async Task BuildTagIndexCommand_ReportsWhatTheBuildActuallyDid()
    {
        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(Indexed: 1180, Skipped: 40, Failed: 14, NsfwCount: 3));

        var viewModel = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);

        viewModel.StatusMessage.Should().NotBeNullOrEmpty(
            "a build that vanishes without a word is indistinguishable from one that did nothing");
        viewModel.StatusMessage.Should().Contain(1180.ToString("N0", CultureInfo.CurrentCulture));
        viewModel.StatusMessage.Should().Contain("40").And.Contain("14");
    }

    [Fact]
    public async Task BuildTagIndexCommand_WhenNothingCouldBeIndexed_SaysSoDistinctly()
    {
        // A failed model download comes back as "everything failed". Reporting
        // that as "indexed 0 · skipped 0 · failed 3" reads like three awkward
        // files rather than "none of this worked".
        var totalFailure = BuildableTagIndex(new TagIndexBuildResult(Indexed: 0, Skipped: 0, Failed: 3, NsfwCount: 0));
        var partial = BuildableTagIndex(new TagIndexBuildResult(Indexed: 1, Skipped: 0, Failed: 2, NsfwCount: 0));

        var failedViewModel = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object, new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object, null, tagIndexService: totalFailure.Object);
        var partialViewModel = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object, new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object, null, tagIndexService: partial.Object);

        await failedViewModel.BuildTagIndexCommand.ExecuteAsync(null);
        await partialViewModel.BuildTagIndexCommand.ExecuteAsync(null);

        failedViewModel.StatusMessage.Should().Contain("failed").And.Contain("log");
        failedViewModel.StatusMessage.Should().NotBe(partialViewModel.StatusMessage,
            "'nothing worked' and 'some files failed' are different situations for the user");
    }

    [Fact]
    public async Task CancelTagIndexCommand_StopsTheRunningBuild_AndReportsItAsCancelled()
    {
        using var buildStarted = new ManualResetEventSlim();
        using var releaseBuild = new ManualResetEventSlim();

        var mockTagIndex = BuildableTagIndex(new TagIndexBuildResult(0, 0, 0, 0));
        mockTagIndex.Setup(t => t.BuildIndexAsync(
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<string> _, IProgress<TagIndexBuildProgress>? _, CancellationToken ct) =>
            {
                buildStarted.Set();
                releaseBuild.Wait(TimeSpan.FromSeconds(30));

                // Mirrors the real service's policy: cancellation propagates.
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new TagIndexBuildResult(0, 0, 0, 0));
            });

        var viewModel = new GenerationGalleryViewModel(
            new Mock<IAppSettingsService>().Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: mockTagIndex.Object);

        viewModel.CancelTagIndexCommand.CanExecute(null).Should().BeFalse("there is nothing to cancel yet");

        var build = viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        buildStarted.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the build must actually start");

        viewModel.IsIndexingTagIndex.Should().BeTrue("the Cancel button is bound to this");
        viewModel.CancelTagIndexCommand.CanExecute(null).Should().BeTrue();

        viewModel.CancelTagIndexCommand.Execute(null);
        releaseBuild.Set();

        var act = async () => await build;
        await act.Should().NotThrowAsync("cancelling is a normal outcome, not an unhandled error");

        viewModel.StatusMessage.Should().Contain("cancelled");
        viewModel.IsIndexingTagIndex.Should().BeFalse();
        viewModel.CancelTagIndexCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task TagFilter_AgainstTheRealService_ShowsTheIndexedMatches_AfterABuildWithTheFilterAlreadyActive()
    {
        // End-to-end repro of a field report: 55 images indexed with "1girl",
        // chip active, rating on Show all — and the grid stayed empty. Runs
        // the REAL TagIndexService against a real SQLite file, with ComfyUI
        // style %placeholder% filenames like the live gallery had, in the
        // exact order the user acted: filter first (index still empty), then
        // the build.
        var galleryPath = CreateTempDirectory();
        var girlA = Path.Combine(galleryPath, "%batch_index%_%counter%_00001_.png");
        var girlB = Path.Combine(galleryPath, "%seed%_00002_.png");
        var other = Path.Combine(galleryPath, "landscape_00003_.png");
        SaveTinyPng(girlA, width: 8);
        SaveTinyPng(girlB, width: 8);
        SaveTinyPng(other, width: 4);

        var dbDir = CreateTempDirectory();
        var options = DiffusionNexusCoreDbContext.CreateOptions(dbDir);
        await using (var context = new DiffusionNexusCoreDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
        }

        var tagging = new Mock<IImageTaggingService>();
        tagging.Setup(t => t.GetModelStatus()).Returns(ModelStatus.Ready);
        tagging.Setup(t => t.TagImageAsync(It.IsAny<string>(), It.IsAny<float>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, float _, CancellationToken _) =>
                ReadImageWidth(path) == 8
                    ? ImageTagResult.Succeeded(new[] { new ImageTagScore("1girl", 0.95f) }, "sensitive", 0.9f, isNsfw: false)
                    : ImageTagResult.Succeeded(new[] { new ImageTagScore("landscape", 0.9f) }, "general", 0.9f, isNsfw: false));
        var tagIndex = new TagIndexService(new TestDbContextFactory(options), tagging.Object);

        var viewModel = CreateGalleryViewModel(galleryPath, tagIndex);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        viewModel.MediaItems.Should().HaveCount(3);

        // Filter first — nothing indexed yet, so the grid legitimately empties.
        viewModel.ToggleTagFilterCommand.Execute("1girl");
        await viewModel.WaitForSortingAsync();
        viewModel.MediaItems.Should().BeEmpty("nothing is indexed yet");

        await viewModel.BuildTagIndexCommand.ExecuteAsync(null);
        await viewModel.WaitForSortingAsync();

        viewModel.IndexedImageCount.Should().Be(3);
        viewModel.MediaItems.Select(i => i.FilePath).Should().BeEquivalentTo(
            new[] { girlA, girlB },
            "the freshly indexed 1girl matches must appear while the chip is active");
    }

    [Fact]
    public async Task DeleteImageCommand_PrunesTheDeletedFileFromTheTagIndex_AndCorrectsTheCounters()
    {
        // Nothing used to remove an index row when its file left the gallery,
        // so "N / M indexed" and the tag cloud drifted permanently stale after
        // the very first delete. Wired against the real service and a real
        // SQLite file so the row deletion is actually observable.
        var galleryPath = CreateTempDirectory();
        var deleted = Path.Combine(galleryPath, "gone.png");
        var kept = Path.Combine(galleryPath, "stays.png");
        SaveTinyPng(deleted);
        SaveTinyPng(kept);

        var dbDir = CreateTempDirectory();
        var options = DiffusionNexusCoreDbContext.CreateOptions(dbDir);
        await using (var context = new DiffusionNexusCoreDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
        }

        var tagging = new Mock<IImageTaggingService>();
        tagging.Setup(t => t.GetModelStatus()).Returns(ModelStatus.Ready);
        tagging.Setup(t => t.TagImageAsync(It.IsAny<string>(), It.IsAny<float>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ImageTagResult.Succeeded(new[] { new ImageTagScore("dog", 0.9f) }, "general", 0.9f, isNsfw: false));
        var tagIndex = new TagIndexService(new TestDbContextFactory(options), tagging.Object);
        (await tagIndex.BuildIndexAsync(new[] { deleted, kept })).Indexed.Should().Be(2);

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);

        var viewModel = CreateGalleryViewModel(galleryPath, tagIndex);
        viewModel.DialogService = mockDialog.Object;
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        // With a non-empty index the load re-runs the filter pass without awaiting it; publishing after the
        // delete would put the deleted item back into MediaItems.
        await viewModel.WaitForSortingAsync();
        viewModel.TotalGalleryImageCount.Should().Be(2);
        viewModel.IndexedImageCount.Should().Be(2);

        var doomed = viewModel.MediaItems.Single(i => string.Equals(i.FilePath, deleted, StringComparison.OrdinalIgnoreCase));
        await viewModel.DeleteImageCommand.ExecuteAsync(doomed);
        await viewModel.WaitForTagIndexPruneAsync();

        (await tagIndex.GetIndexedCountAsync()).Should().Be(1, "the deleted file's index row must be gone");
        (await tagIndex.GetTagsForFilesAsync(new[] { deleted })).Should().BeEmpty();
        (await tagIndex.GetTagsForFilesAsync(new[] { kept })).Should().ContainKey(Path.GetFullPath(kept));

        viewModel.TotalGalleryImageCount.Should().Be(1, "the '/ M' half of the indexed pill counts gallery images");
        viewModel.IndexedImageCount.Should().Be(1, "the 'N /' half tracks rows that were actually removed");
    }

    [Fact]
    public async Task RemovingAnUnindexedImage_LeavesTheIndexedCountAlone()
    {
        // The prune fires for every removed image without first asking whether
        // it was ever indexed, so "no row deleted" must not decrement anything.
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(5);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.RemoveIndexEntriesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        viewModel.DialogService = mockDialog.Object;
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        // With a non-empty index the load re-runs the filter pass without awaiting it; publishing after the
        // delete would put the deleted item back into MediaItems.
        await viewModel.WaitForSortingAsync();

        await viewModel.DeleteImageCommand.ExecuteAsync(viewModel.MediaItems.Single());
        await viewModel.WaitForTagIndexPruneAsync();

        mockTagIndex.Verify(t => t.RemoveIndexEntriesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        viewModel.IndexedImageCount.Should().Be(5);
        viewModel.TotalGalleryImageCount.Should().Be(0);
    }

    [Fact]
    public async Task DeleteImageCommand_WhenThePruneThrows_DoesNotFailTheDelete()
    {
        var galleryPath = CreateTempDirectory();
        File.WriteAllText(Path.Combine(galleryPath, "a.png"), "test");

        var mockTagIndex = new Mock<ITagIndexService>();
        mockTagIndex.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        mockTagIndex.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        mockTagIndex.Setup(t => t.RemoveIndexEntriesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLite Error 5: 'database is locked'."));

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);

        var viewModel = CreateGalleryViewModel(galleryPath, mockTagIndex.Object);
        viewModel.DialogService = mockDialog.Object;
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        // With a non-empty index the load re-runs the filter pass without awaiting it; publishing after the
        // delete would put the deleted item back into MediaItems.
        await viewModel.WaitForSortingAsync();

        await viewModel.DeleteImageCommand.ExecuteAsync(viewModel.MediaItems.Single());
        var act = async () => await viewModel.WaitForTagIndexPruneAsync();

        await act.Should().NotThrowAsync("index pruning is best-effort cleanup, not part of the delete");
        mockTagIndex.Verify(t => t.RemoveIndexEntriesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Once,
            "the assertion above is only meaningful if the prune was actually attempted");
        viewModel.MediaItems.Should().BeEmpty();
    }


    [Fact]
    public async Task DeleteImageCommand_ClearsTheDeletedFilesFavoriteEntry()
    {
        // Delete removed the file and its tag rows but left the name in
        // .favorites.json, so a later file with the same name came back as a
        // favorite and the json never went away.
        var galleryPath = CreateTempDirectory();
        var deleted = Path.Combine(galleryPath, "gone.png");
        var kept = Path.Combine(galleryPath, "stays.png");
        File.WriteAllText(deleted, "test");
        File.WriteAllText(kept, "test");
        var favorites = new ImageFavoritesService();
        await favorites.SetFavoriteAsync(deleted, true);
        await favorites.SetFavoriteAsync(kept, true);

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        var viewModel = CreateGalleryViewModel(galleryPath, new Mock<ITagIndexService>().Object, favoritesService: favorites);
        viewModel.DialogService = mockDialog.Object;
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        var doomed = viewModel.MediaItems.Single(i => string.Equals(i.FilePath, deleted, StringComparison.OrdinalIgnoreCase));
        await viewModel.DeleteImageCommand.ExecuteAsync(doomed);

        (await favorites.IsFavoriteAsync(deleted)).Should().BeFalse();
        (await favorites.IsFavoriteAsync(kept)).Should().BeTrue();
        (await new ImageFavoritesService().GetFavoritesAsync(galleryPath)).Should().BeEquivalentTo(new[] { "stays.png" });
    }

    [Fact]
    public async Task DeleteSelectedCommand_ClearsFavoriteEntries_AndDropsTheJsonWhenNoneRemain()
    {
        var galleryPath = CreateTempDirectory();
        var a = Path.Combine(galleryPath, "a.png");
        var b = Path.Combine(galleryPath, "b.png");
        File.WriteAllText(a, "test");
        File.WriteAllText(b, "test");
        var favorites = new ImageFavoritesService();
        await favorites.SetFavoriteAsync(a, true);
        await favorites.SetFavoriteAsync(b, true);

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        var viewModel = CreateGalleryViewModel(galleryPath, new Mock<ITagIndexService>().Object, favoritesService: favorites);
        viewModel.DialogService = mockDialog.Object;
        await viewModel.LoadMediaCommand.ExecuteAsync(null);
        foreach (var item in viewModel.MediaItems) item.IsSelected = true;
        viewModel.SelectAllFavoritesCommand.CanExecute(null).Should().BeTrue("precondition: favorites exist");
        var hasFavoritesRaised = false;
        viewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(viewModel.HasFavorites)) hasFavoritesRaised = true; };

        await viewModel.DeleteSelectedCommand.ExecuteAsync(null);

        viewModel.MediaItems.Should().BeEmpty();
        File.Exists(Path.Combine(galleryPath, ".favorites.json")).Should().BeFalse();
        viewModel.HasFavorites.Should().BeFalse();
        hasFavoritesRaised.Should().BeTrue("bindings on HasFavorites must be told the last favorite is gone");
        viewModel.SelectAllFavoritesCommand.CanExecute(null).Should().BeFalse();
    }


    [Fact]
    public async Task DeleteImageCommand_WhenTheFileDeleteFails_KeepsTheFavoriteEntry()
    {
        // DeleteFileIfExists swallows a locked file (viewer, generator still
        // writing, antivirus). The file survives, so its star must survive too.
        var galleryPath = CreateTempDirectory();
        var locked = Path.Combine(galleryPath, "locked.png");
        File.WriteAllText(locked, "test");
        var favorites = new ImageFavoritesService();
        await favorites.SetFavoriteAsync(locked, true);

        var mockDialog = new Mock<IDialogService>();
        mockDialog.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        var viewModel = CreateGalleryViewModel(galleryPath, new Mock<ITagIndexService>().Object, favoritesService: favorites);
        viewModel.DialogService = mockDialog.Object;
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        await using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await viewModel.DeleteImageCommand.ExecuteAsync(viewModel.MediaItems.Single());
        }

        File.Exists(locked).Should().BeTrue("the precondition is a delete that failed");
        (await favorites.IsFavoriteAsync(locked)).Should().BeTrue();
        (await new ImageFavoritesService().GetFavoritesAsync(galleryPath)).Should().BeEquivalentTo(new[] { "locked.png" });
    }
    [Fact]
    public async Task LoadMedia_PrunesFavoritesWhoseFilesWereDeletedOutsideTheApp()
    {
        // Files deleted in Explorer never went through the delete command, so
        // the scan reconciles each folder's favorites against what is on disk.
        var galleryPath = CreateTempDirectory();
        var kept = Path.Combine(galleryPath, "kept.png");
        var gone = Path.Combine(galleryPath, "gone.png");
        File.WriteAllText(kept, "test");
        File.WriteAllText(gone, "test");
        var seeding = new ImageFavoritesService();
        await seeding.SetFavoriteAsync(kept, true);
        await seeding.SetFavoriteAsync(gone, true);
        File.Delete(gone);

        var favorites = new ImageFavoritesService();
        var viewModel = CreateGalleryViewModel(galleryPath, new Mock<ITagIndexService>().Object, favoritesService: favorites);
        await viewModel.LoadMediaCommand.ExecuteAsync(null);

        viewModel.MediaItems.Single().IsFavorite.Should().BeTrue();
        (await new ImageFavoritesService().GetFavoritesAsync(galleryPath)).Should().BeEquivalentTo(new[] { "kept.png" });
    }
    public void Dispose()
    {
        foreach (var path in _tempPaths)
        {
            // Best effort: a test that opened a SQLite file may still be
            // holding it through the provider's connection pool. Narrowed to
            // the file-in-use/permission cases — a blanket catch would also
            // hide a real handle leak from ever surfacing.
            try { Directory.Delete(path, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* leave it to the OS */ }
        }
    }

    private string CreateTempDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "DiffusionNexusTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        _tempPaths.Add(root);
        return root;
    }

    private static void SaveTinyPng(string path, int width = 4)
    {
        using var image = SkiaPixels.FromRgbaBytes(new byte[width * 4 * 4], width, 4);
        SkiaPixels.SavePng(image, path);
    }

    private static int ReadImageWidth(string path)
    {
        using var codec = SKCodec.Create(path) ?? throw new InvalidDataException($"Not an image: {path}");
        return codec.Info.Width;
    }

    /// <summary>
    /// A gallery ViewModel over a single enabled folder, with the supplied tag
    /// index service.
    /// </summary>
    private static GenerationGalleryViewModel CreateGalleryViewModel(
        string galleryPath, ITagIndexService? tagIndexService = null, ITaskTracker? taskTracker = null,
        IImageFavoritesService? favoritesService = null)
    {
        var settings = new AppSettings
        {
            ImageGalleries = [new() { FolderPath = galleryPath, IsEnabled = true, Order = 0 }]
        };
        var mockSettings = new Mock<IAppSettingsService>();
        mockSettings.Setup(service => service.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

        return new GenerationGalleryViewModel(
            mockSettings.Object,
            new Mock<IDatasetEventAggregator>().Object,
            new Mock<IDatasetState>().Object,
            null,
            tagIndexService: tagIndexService,
            taskTracker: taskTracker,
            favoritesService: favoritesService);
    }

    /// <summary>
    /// Bounds the wait for a slow call to arrive, so a broken order fails the test instead of hanging it.
    /// </summary>
    private static readonly TimeSpan SlowCallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The first answer of a sequence that must go to the operation the test started first: hands out
    /// <paramref name="slow"/> and signals <paramref name="asked"/>. The view model makes its tag-index calls
    /// inside Task.Run, so two operations started one after the other can reach the index in either order on a
    /// busy thread pool. A test awaits <paramref name="asked"/> before it starts the competing operation;
    /// otherwise that operation can take the slow answer, wait on it, and deadlock the test (CI, 2026-12-06).
    /// </summary>
    private static Task<T> FirstCallGets<T>(TaskCompletionSource<T> slow, TaskCompletionSource asked)
    {
        asked.TrySetResult();
        return slow.Task;
    }

    /// <summary>
    /// A tag index mock whose build succeeds with <paramref name="result"/> and
    /// whose post-build refresh queries all answer harmlessly.
    /// </summary>
    private static Mock<ITagIndexService> BuildableTagIndex(TagIndexBuildResult result)
    {
        var mock = new Mock<ITagIndexService>();
        mock.Setup(t => t.BuildIndexAsync(
                It.IsAny<IReadOnlyList<string>>(), It.IsAny<IProgress<TagIndexBuildProgress>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        mock.Setup(t => t.GetIndexedCountAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(result.Indexed);
        mock.Setup(t => t.GetTagCloudAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TagFrequency>());
        mock.Setup(t => t.GetTagsForFilesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ImageTagLookup>());
        return mock;
    }

    /// <summary>
    /// Runs <paramref name="body"/> on a dedicated non-pool thread, optionally
    /// with <paramref name="context"/> installed, standing in for the UI
    /// thread: work offloaded to the thread pool can never land back on it.
    /// Returns that thread's managed id.
    /// </summary>
    private static int RunOnDedicatedThread(SynchronizationContext? context, Action body)
    {
        var threadId = 0;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                threadId = Environment.CurrentManagedThreadId;
                if (context is not null)
                {
                    SynchronizationContext.SetSynchronizationContext(context);
                }

                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("the operation must complete");
        failure.Should().BeNull();
        return threadId;
    }

    /// <summary>
    /// Stands in for Avalonia's UI synchronization context. Counts every
    /// <see cref="Post"/> and runs the callback inline, so a test can tell
    /// whether <see cref="Progress{T}"/> went through the context it captured
    /// or fired straight off the thread that reported.
    /// </summary>
    private sealed class RecordingSynchronizationContext : SynchronizationContext
    {
        private int _postCount;

        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            d(state);
        }
    }

    private sealed class TestDbContextFactory : IDbContextFactory<DiffusionNexusCoreDbContext>
    {
        private readonly DbContextOptions<DiffusionNexusCoreDbContext> _options;

        public TestDbContextFactory(DbContextOptions<DiffusionNexusCoreDbContext> options) => _options = options;

        public DiffusionNexusCoreDbContext CreateDbContext() => new(_options);

        public Task<DiffusionNexusCoreDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }
}
