namespace DiffusionNexus.Domain.Models;

/// <summary>
/// What the built-in, in-process core is called on screen. It runs the captioning models and the
/// legacy workflows. Every text that names it or sends the user to its tile takes the name from
/// here, so a text cannot point at a tile that is called something else.
/// </summary>
public static class LegacyEngineCore
{
    /// <summary>The name of the core, as a backend and in running text.</summary>
    public const string Name = "Legacy Engine Core";

    /// <summary>The name on its tile in the Installer Manager and in the window the tile opens.</summary>
    public const string TileName = Name + " (Deprecated)";

    /// <summary>The title of the window the tile opens.</summary>
    public const string WorkloadsTitle = TileName + " — Workloads";

    /// <summary>The way to the window its models are installed from.</summary>
    public const string WorkloadsPath = "Installer Manager → " + TileName + " → Workloads";

    /// <summary>The tab of that window with the guided workflows.</summary>
    public const string WorkflowsTab = "Workflows";

    /// <summary>The tab of that window with the captioning models.</summary>
    public const string CaptioningModelsTab = "Captioning Models";
}
