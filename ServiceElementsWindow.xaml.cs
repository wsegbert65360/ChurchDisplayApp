using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ChurchDisplayApp.Models;
using ChurchDisplayApp.Services;

namespace ChurchDisplayApp;

public partial class ServiceElementsWindow : Window
{
    // ── Dependencies ──────────────────────────────────────────────────────────
    private readonly AppSettings _settings = AppSettings.Current;
    private readonly PlaylistManager _playlistManager;

    // Tracks the per-slot UI row containers keyed by slot Id, so we can
    // refresh a single row without rebuilding the whole list.
    private readonly Dictionary<string, Grid> _slotRows = new();
    // Each slot's volume slider and label, so a change to the default can update inheriting slots.
    private readonly Dictionary<string, (Slider Slider, TextBlock Label)> _volumeSliders = new();
    // True while the window itself sets slider values; slider events then are not operator overrides.
    private bool _syncingVolumeSliders;

    // Asked before the playlist is replaced; returns false if the operator cancelled saving/discarding.
    private readonly Func<bool>? _confirmDiscard;
    private DispatcherTimer? _statusTimer;

    /// <summary>Gets how many items this window has added to the playlist so far.</summary>
    public int AddedCount { get; private set; }

    // ── Constructor ───────────────────────────────────────────────────────────
    /// <param name="playlistManager">The playlist to add to.</param>
    /// <param name="confirmDiscard">
    /// Called before the existing playlist is replaced. Return false to cancel (for example, the operator
    /// chose Cancel on the "save changes?" prompt).
    /// </param>
    public ServiceElementsWindow(PlaylistManager playlistManager, Func<bool>? confirmDiscard = null)
    {
        InitializeComponent();
        _playlistManager = playlistManager
            ?? throw new ArgumentNullException(nameof(playlistManager));
        _confirmDiscard = confirmDiscard;

        ValidateStickyFiles();  // Forget files of slots without Remember
        BuildSlotList();        // shows "Checking…" until the background check below answers
        _ = RefreshSlotStatesAsync();

        // A drive plugged in or removed while another window had focus shows as soon as this one is used.
        Activated += (s, e) => _ = RefreshSlotStatesAsync();

        // Load persisted default volume
        DefaultVolumeSlider.Value = _settings.DefaultServiceVolume;
        DefaultVolumeText.Text = $"{(int)(_settings.DefaultServiceVolume * 100)}%";
    }

    // ── Sticky file validation ─────────────────────────────────────────────────
    /// <summary>
    /// Slots without Remember start empty. Remembered files are kept even when their drive is offline: they
    /// show as unavailable (Add disabled) and come back by themselves when the drive does. Only the operator
    /// forgets a remembered file (Clear, or unticking Remember).
    /// </summary>
    private void ValidateStickyFiles()
    {
        if (ServiceSlotFiles.ForgetUnrememberedFiles(_settings.ServiceSlots))
            _settings.Save();
    }

    // Last known state of each slot's file (by slot id). Missing = not checked yet ("Checking…").
    private readonly Dictionary<string, SlotFileState> _slotStates = new();
    private int _slotCheckGeneration;

    /// <summary>
    /// Checks every slot's file in the background (time-limited, so an offline network drive cannot freeze
    /// this window), then updates the rows. Returns the states it found.
    /// </summary>
    private async Task<Dictionary<string, SlotFileState>> RefreshSlotStatesAsync()
    {
        var generation = ++_slotCheckGeneration;
        var slots = _settings.ServiceSlots.Select(s => (Slot: s, Path: s.FilePath)).ToList();
        var states = await Task.Run(() => slots.ToDictionary(
            x => x.Slot.Id,
            x => ServiceSlotFiles.GetState(new ServiceSlot { FilePath = x.Path }, p => FileProbe.Exists(p))));

        // A newer check (or a file chosen meanwhile) wins; only apply results for paths that are unchanged.
        if (generation == _slotCheckGeneration)
        {
            foreach (var (slot, path) in slots)
            {
                if (slot.FilePath != path || !states.TryGetValue(slot.Id, out var state)) continue;
                if (state == SlotFileState.Unavailable && _slotStates.GetValueOrDefault(slot.Id) != SlotFileState.Unavailable)
                    Serilog.Log.Warning("Remembered file for slot '{Slot}' is not available ({Path}); kept.",
                        slot.DisplayName, slot.FilePath);
                _slotStates[slot.Id] = state;
                RefreshSlotRow(slot);
            }
        }
        return states;
    }

    private SlotFileState? KnownState(ServiceSlot slot) =>
        string.IsNullOrEmpty(slot.FilePath) ? SlotFileState.NoFile
        : _slotStates.TryGetValue(slot.Id, out var s) ? s : null;

    // ── Slot list UI ───────────────────────────────────────────────────────────
    /// <summary>
    /// Rebuilds the entire slot list in the ItemsControl.
    /// Call this after adding/removing/reordering slots.
    /// </summary>
    private void BuildSlotList()
    {
        _slotRows.Clear();
        _volumeSliders.Clear();
        var panel = new StackPanel();

        foreach (var slot in _settings.ServiceSlots)
        {
            var row = BuildSlotRow(slot);
            _slotRows[slot.Id] = row;
            panel.Children.Add(row);

            // Separator line
            panel.Children.Add(new Separator { Margin = new Thickness(0, 2, 0, 2) });
        }

        // Use Content since we're bypassing ItemTemplate
        SlotListControl.Content = panel;
    }

    /// <summary>
    /// Builds a single slot row Grid.
    /// Layout: [Name label] [File label] [Select] [Clear] [Add to playlist] [Remember checkbox]
    /// </summary>
    private Grid BuildSlotRow(ServiceSlot slot)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3), Tag = slot.Id };

        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(55) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) }); // volume
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });  // remember

        // Col 0: Slot display name
        var nameLabel = new TextBlock
        {
            Text = slot.DisplayName,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = slot.DisplayName,
            Margin = new Thickness(4, 0, 8, 0),
            FontWeight = FontWeights.SemiBold
        };
        Grid.SetColumn(nameLabel, 0);

        // Col 1: File label — shows filename, "No file selected", or missing indicator
        var fileLabel = BuildFileLabel(slot);
        Grid.SetColumn(fileLabel, 1);

        // Col 2: Select button
        var selectBtn = new Button
        {
            Content = "Select…",
            Padding = new Thickness(8, 4, 8, 4),
            MinWidth = 0,
            Margin = new Thickness(2, 0, 2, 0),
            Tag = slot.Id
        };
        selectBtn.Click += SelectFile_Click;
        Grid.SetColumn(selectBtn, 2);

        // Col 3: Clear button
        var clearBtn = new Button
        {
            Content = "Clear",
            Padding = new Thickness(8, 4, 8, 4),
            MinWidth = 0,
            Margin = new Thickness(2, 0, 2, 0),
            Tag = slot.Id
        };
        clearBtn.Click += ClearSlot_Click;
        Grid.SetColumn(clearBtn, 3);

        // Col 4: Add (Use) button
        var useBtn = new Button
        {
            Content = "Add",
            Padding = new Thickness(8, 4, 8, 4),
            MinWidth = 0,
            Margin = new Thickness(2, 0, 2, 0),
            Tag = slot.Id,
            IsEnabled = KnownState(slot) == SlotFileState.Available, // set once the background check answers
            ToolTip = "Add this file to the playlist"
        };
        useBtn.Click += UseSlot_Click;
        Grid.SetColumn(useBtn, 4);

        // Col 5: Per-slot volume control
        var effectiveVol = ServiceSlotVolumes.Effective(slot, _settings.DefaultServiceVolume);
        var volPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0)
        };
        var volSlider = new Slider
        {
            Width = 55,
            Minimum = 0, Maximum = 1,
            Value = effectiveVol,
            SmallChange = 0.05,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Default volume for this slot when added to playlist (right-click to reset to the default)",
            Tag = slot.Id + "_volslider"
        };
        var volLabel = new TextBlock
        {
            Text = $"{(int)(effectiveVol * 100)}%",
            FontSize = 10,
            Width = 30,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0),
            Tag = slot.Id + "_vollabel"
        };
        volSlider.ValueChanged += (s, e) =>
        {
            var pct = Math.Clamp(e.NewValue, 0.0, 1.0);
            if (volLabel != null) volLabel.Text = $"{(int)(pct * 100)}%";
            // Only the operator moving this slider creates an override, never the window showing a value.
            if (_syncingVolumeSliders) return;
            ServiceSlotVolumes.SetOverride(slot, pct);
            _settings.Save();
        };

        var resetVolumeItem = new MenuItem { Header = "Use default volume" };
        resetVolumeItem.Click += (s, e) =>
        {
            ServiceSlotVolumes.ResetToDefault(slot);
            _settings.Save();
            ShowSlotVolume(slot);
        };
        _volumeSliders[slot.Id] = (volSlider, volLabel);
        volSlider.ContextMenu = new ContextMenu { Items = { resetVolumeItem } };

        volPanel.Children.Add(volSlider);
        volPanel.Children.Add(volLabel);
        Grid.SetColumn(volPanel, 5);

        // Col 6: Remember checkbox
        var rememberCheck = new CheckBox
        {
            IsChecked = slot.IsSticky,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Remember this file between services",
            Tag = slot.Id
        };
        rememberCheck.Checked   += RememberCheck_Changed;
        rememberCheck.Unchecked += RememberCheck_Changed;
        Grid.SetColumn(rememberCheck, 6);

        row.Children.Add(nameLabel);
        row.Children.Add(fileLabel);
        row.Children.Add(selectBtn);
        row.Children.Add(clearBtn);
        row.Children.Add(useBtn);
        row.Children.Add(volPanel);
        row.Children.Add(rememberCheck);

        return row;
    }

    /// <summary>
    /// Creates the file label TextBlock with appropriate style for the slot's current state.
    /// </summary>
    private TextBlock BuildFileLabel(ServiceSlot slot)
    {
        var label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 4, 0),
            Tag = slot.Id + "_label"
        };

        ApplyFileLabelState(label, slot, KnownState(slot));
        return label;
    }

    /// <summary>
    /// Updates the visual state of a file label based on whether a file is assigned and exists.
    /// </summary>
    private static void ApplyFileLabelState(TextBlock label, ServiceSlot slot, SlotFileState? state)
    {
        if (string.IsNullOrEmpty(slot.FilePath))
        {
            label.Text       = "No file selected";
            label.Foreground = Brushes.Gray;
            label.FontStyle  = FontStyles.Italic;
            label.ToolTip    = null;
        }
        else if (state == null)
        {
            label.Text       = $"Checking… {Path.GetFileName(slot.FilePath)}";
            label.Foreground = Brushes.Gray;
            label.FontStyle  = FontStyles.Italic;
            label.ToolTip    = slot.FilePath;
        }
        else if (state == SlotFileState.Unavailable)
        {
            label.Text       = $"⚠ Not available: {Path.GetFileName(slot.FilePath)}";
            label.Foreground = Brushes.Red;
            label.FontStyle  = FontStyles.Italic;
            label.ToolTip    = $"{slot.FilePath}\nThe drive may be disconnected. The file is still remembered and " +
                               "can be added once it is available again. Use Clear to forget it.";
        }
        else
        {
            label.Text       = Path.GetFileName(slot.FilePath);
            label.Foreground = Brushes.DarkGreen;
            label.FontStyle  = FontStyles.Normal;
            label.ToolTip    = slot.FilePath;
        }
    }

    /// <summary>
    /// Refreshes just the file label and Add button in an existing row without rebuilding everything.
    /// </summary>
    private void RefreshSlotRow(ServiceSlot slot)
    {
        if (!_slotRows.TryGetValue(slot.Id, out var row)) return;

        foreach (var child in row.Children)
        {
            if (child is TextBlock tb && tb.Tag is string tag && tag == slot.Id + "_label")
                ApplyFileLabelState(tb, slot, KnownState(slot));

            if (child is Button btn && btn.Tag is string btnTag && btnTag == slot.Id && btn.Content?.ToString() == "Add")
                btn.IsEnabled = KnownState(slot) == SlotFileState.Available;
        }
    }

    // ── Slot row event handlers ────────────────────────────────────────────────
    private void SelectFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        var slot = GetSlot(id);
        if (slot == null) return;

        var dlg = new OpenFileDialog
        {
            Filter = MediaConstants.GetAllMediaFilter(),
            Title  = $"Select: {slot.DisplayName}"
        };

        // Open in this slot's last-used folder, falling back to global last directory
        var startDir = slot.LastUsedFolder ?? _settings.LastMediaDirectory;
        if (!string.IsNullOrEmpty(startDir) && Directory.Exists(startDir))
            dlg.InitialDirectory = startDir;

        if (dlg.ShowDialog() == true)
        {
            slot.FilePath       = dlg.FileName;
            slot.LastUsedFolder = Path.GetDirectoryName(dlg.FileName);
            _settings.LastMediaDirectory = slot.LastUsedFolder; // Also update global fallback
            _settings.Save();

            _slotStates.Remove(slot.Id); // "Checking…" until the background check answers
            RefreshSlotRow(slot);
            _ = RefreshSlotStatesAsync();
        }
    }

    private void ClearSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        var slot = GetSlot(id);
        if (slot == null) return;

        slot.FilePath = null;
        _settings.Save();
        _slotStates[slot.Id] = SlotFileState.NoFile;
        RefreshSlotRow(slot);
    }

    private void DefaultVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var clamped = Math.Clamp(e.NewValue, 0.0, 1.0);
        if (DefaultVolumeText != null)
            DefaultVolumeText.Text = $"{(int)(clamped * 100)}%";

        // Persist the default volume so it survives between sessions
        _settings.DefaultServiceVolume = clamped;
        _settings.Save();

        // Every slot that follows the default shows (and will use) the new value; overrides stay as they are.
        foreach (var slot in _settings.ServiceSlots.Where(ServiceSlotVolumes.IsInherited))
            ShowSlotVolume(slot);
    }

    /// <summary>Shows a slot's effective volume on its slider without turning it into an override.</summary>
    private void ShowSlotVolume(ServiceSlot slot)
    {
        if (!_volumeSliders.TryGetValue(slot.Id, out var controls)) return;
        _syncingVolumeSliders = true;
        try
        {
            var value = ServiceSlotVolumes.Effective(slot, _settings.DefaultServiceVolume);
            controls.Slider.Value = value;
            controls.Label.Text = $"{(int)(value * 100)}%";
        }
        finally
        {
            _syncingVolumeSliders = false;
        }
    }

    private async void UseSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        var slot = GetSlot(id);
        if (slot == null) return;

        if (string.IsNullOrEmpty(slot.FilePath))
        {
            MessageBox.Show($"No valid file assigned to '{slot.DisplayName}'.",
                "No File", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Checked in the background: an offline network drive cannot freeze this window.
        var path = slot.FilePath;
        btn.IsEnabled = false;
        var check = await PlaylistManager.CheckFilesAsync(new[] { path });
        if (check.Accepted.Count == 0)
        {
            _slotStates[slot.Id] = SlotFileState.Unavailable;
            RefreshSlotRow(slot);
            SetStatus($"'{slot.DisplayName}' was not added: {check.Skipped[0].Reason}");
            return;
        }

        var volume = EffectiveVolume(slot);
        PrepareNewServiceIfEmptied();
        AddedCount += _playlistManager.AddCheckedFiles(check.Accepted, volume);
        RefreshSlotRow(slot);
        SetStatus($"Added '{slot.DisplayName}' at {(int)(volume * 100)}%");
    }

    /// <summary>
    /// A saved playlist the operator emptied item by item is not the place for a new service: forget its file
    /// so Save asks for a new name instead of overwriting it.
    /// </summary>
    private void PrepareNewServiceIfEmptied()
    {
        if (_playlistManager.StartNewIfEmptied())
            Serilog.Log.Information("Service builder: the emptied saved playlist was set aside; the service is a new, untitled playlist");
    }

    private void RememberCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not string id) return;
        var slot = GetSlot(id);
        if (slot == null) return;

        slot.IsSticky = cb.IsChecked == true;
        _settings.Save();
    }

    // ── Bottom bar button handlers ─────────────────────────────────────────────
    private bool _makingService;

    private async void MakeService_Click(object sender, RoutedEventArgs e)
    {
        if (_makingService) return; // a second press while the files are being checked
        _makingService = true;
        try
        {
            await MakeServiceAsync();
        }
        finally
        {
            _makingService = false;
        }
    }

    private async Task MakeServiceAsync()
    {
        // Every file is checked in the background, time-limited, so an offline drive cannot freeze the window.
        SetStatus("Checking files…");
        var states = await RefreshSlotStatesAsync();
        if (!IsLoaded) return;

        var validSlots = _settings.ServiceSlots
            .Where(s => states.GetValueOrDefault(s.Id) == SlotFileState.Available)
            .ToList();
        var unavailable = _settings.ServiceSlots
            .Where(s => states.GetValueOrDefault(s.Id) == SlotFileState.Unavailable)
            .Select(s => s.DisplayName)
            .ToList();

        if (validSlots.Count == 0)
        {
            MessageBox.Show(unavailable.Count > 0
                    ? "None of the assigned files are available right now. Reconnect the drive holding:\n" +
                      string.Join("\n", unavailable)
                    : "No slots have valid files assigned. Please select files first.",
                "Nothing to Add", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Same validation as Add Files and drag-and-drop, done before anything is cleared, so a replacement that
        // turns out to be unusable never empties the current playlist.
        var check = await PlaylistManager.CheckFilesAsync(validSlots.Select(s => s.FilePath!));
        if (!IsLoaded) return;
        var accepted = new HashSet<string>(check.Accepted, StringComparer.OrdinalIgnoreCase);
        validSlots = validSlots.Where(s => accepted.Contains(s.FilePath!)).ToList();
        if (validSlots.Count == 0)
        {
            MessageBox.Show(this, PlaylistManager.DescribeAdd(0, check.Skipped) + "\n\nThe playlist was not changed.",
                "Nothing to Add", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        unavailable.AddRange(check.Skipped.Select(s =>
            $"{_settings.ServiceSlots.FirstOrDefault(slot => slot.FilePath == s.Path)?.DisplayName ?? Path.GetFileName(s.Path)} ({s.Reason})"));

        if (unavailable.Count > 0)
        {
            var go = MessageBox.Show(this,
                "These slots' files cannot be used right now (not available or unsupported) and will be left out:\n" +
                string.Join("\n", unavailable) + "\n\nContinue without them?",
                "Some Files Not Available", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (go != MessageBoxResult.Yes)
                return;
        }

        // Pressing this twice (or with a playlist already open) would otherwise duplicate everything.
        if (_playlistManager.Items.Count > 0)
        {
            var choice = MessageBox.Show(
                this,
                $"The playlist already has {_playlistManager.Items.Count} item(s).\n\n" +
                "Yes = replace the playlist with this service (stops anything playing now)\n" +
                "No = add these to the end\n" +
                "Cancel = go back",
                "Send to Playlist",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel)
                return;

            if (choice == MessageBoxResult.Yes)
            {
                if (_confirmDiscard != null && !_confirmDiscard())
                    return;

                _playlistManager.Clear();
            }
        }
        else
        {
            // Building a service into a saved playlist that was emptied item by item: a new service, so the
            // old file is forgotten and Save asks for a name (it must not overwrite that playlist).
            PrepareNewServiceIfEmptied();
        }

        // Files were checked above; add them without touching the disk again on this thread.
        foreach (var slot in validSlots)
            AddedCount += _playlistManager.AddCheckedFiles(new[] { slot.FilePath! }, EffectiveVolume(slot));

        DialogResult = true;
        Close();
    }



    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    // ── Settings panel ─────────────────────────────────────────────────────────
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var settingsWindow = new ServiceElementsSettingsWindow(_settings)
        {
            Owner = this
        };

        if (settingsWindow.ShowDialog() == true)
        {
            _settings.Save();
            BuildSlotList(); // Rebuild in case slots were added/removed/renamed
            _ = RefreshSlotStatesAsync();
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────
    /// <summary>Shows a short confirmation next to the buttons instead of a pop-up.</summary>
    private void SetStatus(string message)
    {
        StatusText.Text = message;

        _statusTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _statusTimer.Stop();
        _statusTimer.Tick -= StatusTimer_Tick;
        _statusTimer.Tick += StatusTimer_Tick;
        _statusTimer.Start();
    }

    private void StatusTimer_Tick(object? sender, EventArgs e)
    {
        _statusTimer?.Stop();
        StatusText.Text = string.Empty;
    }

    private ServiceSlot? GetSlot(string id) =>
        _settings.ServiceSlots.FirstOrDefault(s => s.Id == id);

    /// <summary>Returns the slot's saved volume, falling back to the global slider if not set.</summary>
    private double EffectiveVolume(ServiceSlot slot) =>
        ServiceSlotVolumes.Effective(slot, DefaultVolumeSlider.Value);
}
