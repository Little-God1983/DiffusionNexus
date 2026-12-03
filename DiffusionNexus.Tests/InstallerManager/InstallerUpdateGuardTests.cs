using DiffusionNexus.Domain.Entities;
using DiffusionNexus.Domain.Enums;
using DiffusionNexus.Domain.Services;
using DiffusionNexus.Domain.Services.UnifiedLogging;
using DiffusionNexus.UI.Services;
using DiffusionNexus.UI.ViewModels;
using FluentAssertions;
using Moq;

namespace DiffusionNexus.Tests.InstallerManager;

/// <summary>
/// #689: two updates must never work on the same environment at once, also not after the list was
/// rebuilt while the first one runs.
/// </summary>
public sealed class InstallerUpdateGuardTests
{
    private const string Folder = @"E:\AI\Toolkit";

    private readonly Mock<IDialogService> _dialogs = new();
    private readonly Mock<IInstallerUpdateService> _updates = new();
    private readonly List<string> _started = [];
    private readonly TaskCompletionSource<UpdateResult> _first = new();
    private UpdateCheckResult _check = new(true, "a", "b", "1 commit");

    public InstallerUpdateGuardTests()
    {
        _updates.SetupGet(u => u.SupportedTypes).Returns(new HashSet<InstallerType> { InstallerType.AIToolkit });
        _updates.Setup(u => u.CheckForUpdatesAsync(It.IsAny<string>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => _check);
        _updates.Setup(u => u.UpdateAsync(It.IsAny<string>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
                .Returns((string path, IProgress<string>? _, CancellationToken _) =>
                {
                    _started.Add(path);
                    return _started.Count == 1 ? _first.Task : Task.FromResult(new UpdateResult(true, null, "done"));
                });
    }

    private static InstallerPackage Row(int id, string path) => new()
    {
        Id = id, Name = $"Toolkit {id}", Type = InstallerType.AIToolkit, InstallationPath = path, ExecutablePath = null,
        IsUpdateAvailable = true
    };

    private readonly Mock<IUnifiedLogger> _log = new();
    private bool _savingFails;

    private async Task<InstallerManagerViewModel> LoadedVm(params InstallerPackage[] rows)
    {
        var vm = EngineTestHarness.CreateInstallerManagerViewModel(
            rows, dialogMock: _dialogs, updateServices: [_updates.Object], loggerMock: _log,
            onSave: () => { if (_savingFails) throw new InvalidOperationException("database is locked"); });
        await vm.LoadInstallationsCommand.ExecuteAsync(null);
        return vm;
    }

    private static InstallerPackageCardViewModel CardOf(InstallerManagerViewModel vm, int id) =>
        vm.InstallerCards.Single(c => c.Id == id && c.Type == InstallerType.AIToolkit);

    private void VerifyRefused(Times times) =>
        _dialogs.Verify(d => d.ShowMessageAsync("Update already running", It.Is<string>(m => m.Contains("Toolkit 1"))), times);

    [Fact]
    public async Task A_second_update_of_the_same_package_is_refused_and_the_first_stays_visible()
    {
        var vm = await LoadedVm(Row(1, Folder));
        var states = new List<bool>();
        vm.InstallerUpdateStateChanged += (_, e) => states.Add(e.IsUpdating);

        var first = vm.UpdatePackageByIdAsync(1);
        await vm.UpdatePackageByIdAsync(1);

        _started.Should().ContainSingle();
        VerifyRefused(Times.Once());
        CardOf(vm, 1).IsUpdating.Should().BeTrue();
        states.Should().Equal([true], "the refused one must not tell the console that nothing is running");

        _first.SetResult(new UpdateResult(true, null, "done"));
        await first;
        await vm.UpdatePackageByIdAsync(1);
        _started.Should().HaveCount(2, "the folder is free again");
    }

    [Theory]
    [InlineData(@"e:\ai\toolkit\")]
    [InlineData(@"E:\AI\Toolkit\AI-Toolkit")]
    [InlineData(@"E:\AI")]
    public async Task Another_package_in_the_same_folder_or_around_it_is_refused(string otherPath)
    {
        // A toolkit can be added by its own folder and by the one around it: one environment, two rows.
        var vm = await LoadedVm(Row(1, Folder), Row(2, otherPath));

        var first = vm.UpdatePackageByIdAsync(1);
        await vm.UpdatePackageByIdAsync(2);

        _started.Should().ContainSingle();
        VerifyRefused(Times.Once());
        CardOf(vm, 2).IsUpdating.Should().BeFalse();
        _first.SetResult(new UpdateResult(true, null, "done"));
        await first;
    }

    [Fact]
    public async Task A_package_in_another_folder_is_updated_meanwhile()
    {
        var vm = await LoadedVm(Row(1, Folder), Row(2, Folder + "-2"));

        var first = vm.UpdatePackageByIdAsync(1);
        await vm.UpdatePackageByIdAsync(2);

        _started.Should().Equal(Folder, Folder + "-2");
        VerifyRefused(Times.Never());
        _first.SetResult(new UpdateResult(true, null, "done"));
        await first;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]   // all installed, but a package does not fit: another press would not help
    public async Task A_rebuilt_list_shows_the_running_update_and_its_end(bool success, bool upToDate)
    {
        var vm = await LoadedVm(Row(1, Folder));
        var before = CardOf(vm, 1);
        var first = vm.UpdatePackageByIdAsync(1);

        await vm.LoadInstallationsCommand.ExecuteAsync(null);

        var rebuilt = CardOf(vm, 1);
        rebuilt.Should().NotBeSameAs(before);
        rebuilt.IsUpdating.Should().BeTrue();
        rebuilt.UpdateStatusMessage.Should().Be("Starting update...");
        await vm.UpdatePackageByIdAsync(1);
        _started.Should().ContainSingle();

        _first.SetResult(new UpdateResult(success, null, "result") { IsUpToDate = upToDate });
        await first;

        rebuilt.IsUpdating.Should().BeFalse();
        rebuilt.UpdateStatusMessage.Should().BeNull();
        rebuilt.IsUpdateAvailable.Should().Be(!upToDate);
    }

    [Theory]
    [InlineData(1, Folder)]
    [InlineData(2, Folder + @"\AI-Toolkit")]
    public async Task Nothing_is_started_in_or_deleted_from_a_folder_that_is_updated(int id, string path)
    {
        var vm = await LoadedVm(id == 1 ? [Row(1, Folder)] : [Row(1, Folder), Row(id, path)]);
        var first = vm.UpdatePackageByIdAsync(1);
        var card = CardOf(vm, id);

        await card.LaunchCommand.ExecuteAsync(null);
        await card.DeleteFromDiskCommand.ExecuteAsync(null);

        (await vm.MayLaunchAsync(id)).Should().BeFalse("the console asks here before it starts one");
        await card.RestartCommand.ExecuteAsync(null);

        _dialogs.Verify(d => d.ShowMessageAsync("Cannot Launch", It.Is<string>(m => m.Contains("Toolkit 1"))), Times.Exactly(3));
        _dialogs.Verify(d => d.ShowMessageAsync("Cannot Delete", It.Is<string>(m => m.Contains("Toolkit 1"))), Times.Once());
        _dialogs.Verify(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never());

        _first.SetResult(new UpdateResult(true, null, "done"));
        await first;
        await card.LaunchCommand.ExecuteAsync(null);
        _dialogs.Verify(d => d.ShowMessageAsync("No Executable", It.IsAny<string>()), Times.Once(), "the folder is free again");
        (await vm.MayLaunchAsync(id)).Should().BeTrue();
    }

    [Theory]
    [InlineData(Folder + @"\ComfyUI", true)]
    [InlineData(Folder, false)]   // the same folder, added as something else
    public async Task Another_app_inside_the_folder_can_be_started_meanwhile(string path, bool expected)
    {
        // The toolkit can be added by a folder that holds other apps as well, with environments of their own.
        var other = Row(2, path);
        other.Type = InstallerType.ComfyUI;
        var vm = await LoadedVm(Row(1, Folder), other);
        var first = vm.UpdatePackageByIdAsync(1);

        (await vm.MayLaunchAsync(2)).Should().Be(expected);

        _first.SetResult(new UpdateResult(true, null, "done"));
        await first;
    }

    [Fact]
    public async Task A_path_that_is_edited_during_the_update_does_not_free_the_folder()
    {
        var vm = await LoadedVm(Row(1, Folder), Row(2, Folder));
        var first = vm.UpdatePackageByIdAsync(1);

        CardOf(vm, 1).InstallationPath = @"E:\Elsewhere";
        await vm.UpdatePackageByIdAsync(2);

        _started.Should().Equal([Folder], "that one is still being changed");
        VerifyRefused(Times.Once());
        _first.SetResult(new UpdateResult(true, null, "done"));
        await first;
    }

    [Fact]
    public async Task A_package_is_not_removed_from_the_list_while_it_is_updated()
    {
        var vm = await LoadedVm(Row(1, Folder));
        var first = vm.UpdatePackageByIdAsync(1);

        await CardOf(vm, 1).RemoveCommand.ExecuteAsync(null);

        _dialogs.Verify(d => d.ShowMessageAsync("Cannot Remove", It.Is<string>(m => m.Contains("Toolkit 1"))), Times.Once());
        _dialogs.Verify(d => d.ShowRemoveInstallationDialogAsync(It.IsAny<RemoveInstallationPrompt>()), Times.Never());
        _first.SetResult(new UpdateResult(true, null, "done"));
        await first;
    }

    [Fact]
    public void The_card_offers_no_launch_while_it_is_updated()
    {
        var card = new InstallerPackageCardViewModel(Row(1, Folder));
        var changed = new List<string?>();
        card.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        card.ShowLaunchButton.Should().BeTrue();

        card.IsUpdating = true;

        card.ShowLaunchButton.Should().BeFalse();
        card.ShowActionsPanel.Should().BeFalse("an empty panel would only take space");
        changed.Should().Contain([nameof(card.ShowLaunchButton), nameof(card.ShowActionsPanel)]);
    }

    [Theory]
    [InlineData(Folder + @"\AI-Toolkit", true)]
    [InlineData(Folder + "-2", false)]
    public async Task A_toolkit_that_runs_from_another_entry_of_the_folder_is_stopped_first(string otherPath, bool stopped)
    {
        var vm = await LoadedVm(Row(1, Folder), Row(2, otherPath));
        CardOf(vm, 2).IsRunning = true;
        _first.SetResult(new UpdateResult(true, null, "done"));

        await vm.UpdatePackageByIdAsync(1);

        _log.Verify(l => l.Info(LogCategory.Installation, "Toolkit 2", It.Is<string>(m => m.Contains("Stopping")), It.IsAny<string?>()),
            stopped ? Times.Once() : Times.Never());
        _started.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, "Update Complete")]
    [InlineData(false, "Update Failed")]
    public async Task The_result_is_shown_also_when_the_new_version_cannot_be_saved(bool success, string title)
    {
        var vm = await LoadedVm(Row(1, Folder));
        _savingFails = true;
        _first.SetResult(new UpdateResult(success, "bbbbbbb", "what happened"));

        await vm.UpdatePackageByIdAsync(1);

        _dialogs.Verify(d => d.ShowMessageAsync(title, "what happened"), Times.Once());
        _dialogs.Verify(d => d.ShowMessageAsync("Error", It.IsAny<string>()), Times.Never());
        CardOf(vm, 1).VersionDisplay.Should().Be("bbbbbbb", "the code is at that version, saved or not");
    }

    [Fact]
    public async Task A_declined_or_failed_update_leaves_the_folder_free()
    {
        var vm = await LoadedVm(Row(1, Folder));
        _check = _check with { ConfirmationMessage = "This goes back." };
        _dialogs.Setup(d => d.ShowConfirmAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false);
        await vm.UpdatePackageByIdAsync(1);
        _started.Should().BeEmpty();

        _check = _check with { ConfirmationMessage = null };
        _first.SetException(new InvalidOperationException("broken"));
        await vm.UpdatePackageByIdAsync(1);
        await vm.UpdatePackageByIdAsync(1);

        _started.Should().HaveCount(2);
        VerifyRefused(Times.Never());
    }
}
