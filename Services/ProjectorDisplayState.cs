namespace ChurchDisplayApp.Services;

/// <summary>What the congregation is seeing, as shown to the operator.</summary>
public enum ProjectorStatus
{
    /// <summary>Output is on the projector and showing media.</summary>
    Connected,
    /// <summary>Output is on the projector but black (blanked, or nothing loaded).</summary>
    Blanked,
    /// <summary>The operator hid the output.</summary>
    Hidden,
    /// <summary>A display change is being recovered from.</summary>
    Reconnecting,
    /// <summary>The projector is not connected; the output is held hidden.</summary>
    Disconnected,
    /// <summary>The output could not be placed, or the operator must choose a projector.</summary>
    Error,
    /// <summary>Single-screen test window on the operator's screen.</summary>
    TestWindow
}

/// <summary>The last known state of the link to the projector, set by placement and recovery.</summary>
public enum ProjectorLink { Unknown, Connected, Reconnecting, Disconnected, Error }

/// <summary>
/// One shared description of the projector output, read by the status indicator, the operator preview and the
/// display-sleep guard so they can never disagree.
/// </summary>
public sealed class ProjectorDisplayState
{
    public ProjectorStatus Status { get; private set; } = ProjectorStatus.Reconnecting;
    public int? Width { get; private set; }
    public int? Height { get; private set; }

    /// <summary>Raised when <see cref="Status"/> or the resolution changes.</summary>
    public event EventHandler? Changed;

    /// <summary>True when the congregation could be seeing the output (media or black), so the display must stay awake.</summary>
    public bool OutputOnProjector => Status is ProjectorStatus.Connected or ProjectorStatus.Blanked;

    public void Update(ProjectorStatus status, int? width, int? height)
    {
        if (status == Status && width == Width && height == Height)
            return;
        Status = status;
        Width = width;
        Height = height;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Works out the status from the operator's intent, the window, what it shows and the projector link.
    /// Kept pure so every combination can be tested.
    /// </summary>
    public static ProjectorStatus Compute(bool outputWanted, bool windowVisible, bool showingContent,
        bool singleScreenTest, ProjectorLink link)
    {
        if (!outputWanted)
            return ProjectorStatus.Hidden;
        if (singleScreenTest && windowVisible)
            return ProjectorStatus.TestWindow;
        if (link == ProjectorLink.Error)
            return ProjectorStatus.Error;
        if (link == ProjectorLink.Disconnected)
            return ProjectorStatus.Disconnected;
        if (link == ProjectorLink.Reconnecting || !windowVisible)
            return ProjectorStatus.Reconnecting;
        return showingContent ? ProjectorStatus.Connected : ProjectorStatus.Blanked;
    }

    /// <summary>Indicator text, e.g. "Projector Connected · 1920 × 1080".</summary>
    public static string Describe(ProjectorStatus status, int? width = null, int? height = null) => status switch
    {
        ProjectorStatus.Connected => width is > 0 && height is > 0
            ? $"Projector Connected · {width} × {height}" : "Projector Connected",
        ProjectorStatus.Blanked => "Projector Blanked",
        ProjectorStatus.Hidden => "Projector Hidden",
        ProjectorStatus.Reconnecting => "Projector Reconnecting",
        ProjectorStatus.Disconnected => "Projector Disconnected",
        ProjectorStatus.Error => "Display Error",
        ProjectorStatus.TestWindow => "Single-Screen Test",
        _ => status.ToString()
    };

    /// <summary>Label for the operator preview: makes clear whether the congregation sees what the preview shows.</summary>
    public static string PreviewLabel(ProjectorStatus status) => status switch
    {
        ProjectorStatus.Connected => "Live Output Preview",
        ProjectorStatus.Blanked => "Projector Blanked (black)",
        ProjectorStatus.Hidden => "Preview Only · Projector Hidden",
        ProjectorStatus.Disconnected => "Preview Only · Projector Disconnected",
        ProjectorStatus.Reconnecting => "Preview Only · Projector Reconnecting",
        ProjectorStatus.Error => "Preview Only · Display Error",
        ProjectorStatus.TestWindow => "Single-Screen Test Preview",
        _ => "Live Output"
    };
}
