using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using DiffusionNexus.DataAccess.UnitOfWork;
using DiffusionNexus.Domain.Entities;
using DiffusionNexus.Domain.Enums;
using DiffusionNexus.Domain.Services;
using DiffusionNexus.Domain.Services.UnifiedLogging;
using DiffusionNexus.UI.Services;
using DiffusionNexus.UI.ViewModels;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DiffusionNexus.IntegrationTests;

/// <summary>
/// #689: the console rebuilds its tabs when a package is added or removed. A tab whose update runs
/// must stay "Updating" then, or it offers the same update (and Start) a second time.
/// </summary>
public class UnifiedConsoleUpdateStateTests
{
    private readonly Mock<IInstallerUpdateService> _updates = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();

    private UnifiedConsoleViewModel CreateConsole()
    {
        var logger = new Mock<IUnifiedLogger>();
        logger.Setup(l => l.LogStream).Returns(Mock.Of<IObservable<LogEntry>>());
        logger.Setup(l => l.GetEntries(It.IsAny<LogCategory?>(), It.IsAny<LogLevel?>())).Returns([]);

        _unitOfWork.Setup(u => u.InstallerPackages.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new InstallerPackage
            {
                Id = 7, Name = "AI Toolkit", Type = InstallerType.AIToolkit,
                InstallationPath = AppContext.BaseDirectory, ExecutablePath = null
            }
        ]);
        // While the packages are updated, the check finds the unfinished ones.
        _updates.SetupGet(u => u.SupportedTypes).Returns(new HashSet<InstallerType> { InstallerType.AIToolkit });
        _updates.Setup(u => u.CheckForUpdatesAsync(It.IsAny<string>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new UpdateCheckResult(true, "a", "a", "The Python packages need an update"));

        var console = new UnifiedConsoleViewModel(logger.Object, Mock.Of<ITaskTracker>());
        console.InitializeInstanceManagement(new PackageProcessManager(),
            new ServiceCollection().AddSingleton(_unitOfWork.Object).AddSingleton(_updates.Object).BuildServiceProvider());
        Dispatcher.UIThread.RunJobs();
        return console;
    }

    private static InstallerUpdateStateEventArgs State(bool updating, bool available) => new(7, updating, available, null);

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Start_asks_whether_the_folder_is_being_updated(bool mayLaunch)
    {
        // The toolkit can be updated by another entry, so this tab itself is not "Updating".
        var console = CreateConsole();
        var asked = new List<int>();
        console.SetLaunchGuard(id =>
        {
            asked.Add(id);
            return Task.FromResult(mayLaunch);
        });

        console.LaunchInstanceCommand.Execute(console.InstanceTabs.Single());
        Dispatcher.UIThread.RunJobs();

        asked.Should().Equal(7);
        _unitOfWork.Verify(u => u.InstallerPackages.GetByIdAsync(7, It.IsAny<CancellationToken>()),
            mayLaunch ? Times.Once() : Times.Never(), "that is the first step of a start");

        console.RestartInstanceCommand.Execute(console.InstanceTabs.Single());
        Dispatcher.UIThread.RunJobs();
        asked.Should().Equal([7, 7], "a restart ends with a start");
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rebuilt_tab_stays_updating_until_the_update_ends(bool success)
    {
        var console = CreateConsole();
        console.OnExternalUpdateStateChanged(State(updating: true, available: true));
        Dispatcher.UIThread.RunJobs();
        var before = console.InstanceTabs.Single();

        await console.RefreshInstancesAsync();
        Dispatcher.UIThread.RunJobs();

        var rebuilt = console.InstanceTabs.Single();
        rebuilt.Should().NotBeSameAs(before);
        rebuilt.IsUpdating.Should().BeTrue();
        rebuilt.ShowUpdateButton.Should().BeFalse();
        rebuilt.ShowStartButton.Should().BeFalse();

        console.OnExternalUpdateStateChanged(State(updating: false, available: !success));
        Dispatcher.UIThread.RunJobs();

        rebuilt.IsUpdating.Should().BeFalse();
        rebuilt.ShowUpdateButton.Should().Be(!success, "a check from during the update must not bring the button back");

        await console.RefreshInstancesAsync();
        Dispatcher.UIThread.RunJobs();
        console.InstanceTabs.Single().IsUpdating.Should().BeFalse();
    }
}
