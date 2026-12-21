using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FitsPhotometry.Core;
using FitsPhotometry.Core.Camera;
using FitsPhotometry.Core.Fits;
using FitsPhotometry.Core.Meter;
using FitsPhotometry.Core.Photometry;
using SimpleFitsViewer.Services;

namespace SimpleFitsViewer.ViewModels;

/// <summary>
/// Minimal v2.2.0 viewer/aperture-photometry ViewModel -- proves the FitsPhotometry.Core
/// pipeline end to end (open -> display -> click aperture -> Exposure Meter). Feature parity
/// with the Python v1.4.0 app (histogram editing, WCS readout, header editor, sequence
/// playback, help-icon popups) is intentionally deferred to follow-up passes.
/// </summary>
public partial class MainWindowViewModel : ViewModelBase
{
    /// <summary>
    /// v2.1.0: camera profiles live in %AppData%\SimpleFitsViewer\, NOT next to the executable.
    ///
    /// They used to be written to AppContext.BaseDirectory, i.e. the app's own bin folder. That
    /// silently tied a user's saved calibration to one build output directory: installing or
    /// building a new version created a fresh empty store and the profiles "disappeared" (they
    /// were still on disk, stranded under the old version's bin\). It also meant a clean/rebuild
    /// or reinstall could take real user data with it -- user data does not belong in the install
    /// directory.
    ///
    /// MigrateLegacyProfiles below moves any old beside-the-exe files across on first run, so
    /// nobody has to notice this happened.
    /// </summary>
    private static readonly string AppDataDir = AppPaths.ConfigDir;

    private static readonly string ProfilePath =
        System.IO.Path.Combine(AppDataDir, "camera_profile.json");
    private static readonly string LibraryPath =
        System.IO.Path.Combine(AppDataDir, "camera_profile_library.json");
    // #18: remembers which named profile was last active, so it is re-selected + applied on startup.
    private static readonly string LastProfilePath =
        System.IO.Path.Combine(AppDataDir, "last_profile.txt");
    // #32: name of the LOCKED named profile (absent = not locked). Survives restarts.
    private static readonly string LockedProfilePath =
        System.IO.Path.Combine(AppDataDir, "locked_profile.txt");
    // #36: which tab of the photometry pane was open (0 Measure, 1 Camera, 2 Exposure).
    private static readonly string RightTabPath =
        System.IO.Path.Combine(AppDataDir, "right_tab.txt");

    private static readonly string LegacyProfilePath =
        System.IO.Path.Combine(AppContext.BaseDirectory, "camera_profile.json");
    private static readonly string LegacyLibraryPath =
        System.IO.Path.Combine(AppContext.BaseDirectory, "camera_profile_library.json");

    /// <summary>Copies pre-v2.1.0 beside-the-exe profile files into %AppData% if nothing is there
    /// yet. Copy, not move: leaving the originals in place means an older build run afterwards
    /// still finds its own data, and nothing is destroyed if this misfires.</summary>
    private static void MigrateLegacyProfiles()
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppDataDir);
            if (!System.IO.File.Exists(ProfilePath) && System.IO.File.Exists(LegacyProfilePath))
                System.IO.File.Copy(LegacyProfilePath, ProfilePath);
            if (!System.IO.File.Exists(LibraryPath) && System.IO.File.Exists(LegacyLibraryPath))
                System.IO.File.Copy(LegacyLibraryPath, LibraryPath);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogException("Migrating camera profiles to AppData", ex);
        }
    }

    private readonly List<NamedCameraProfile> _library;

    private float[] _pixels = [];
    private int _width;
    private int _height;
    private double _dataMin, _dataMax;

    // v2.0.1: Black/White levels are fractions of [_stretchMin, _stretchMax] -- a ROBUST
    // display range -- not of the raw [_dataMin, _dataMax]. On a real frame the raw range is
    // dominated by a handful of saturated star cores: measured on a 6248x4176 light frame,
    // data spanned 256..65535 ADU while 99.99% of pixels sat below 5127, so the entire useful
    // stretch window (ZScale 528..903, 375 ADU wide) occupied just 0.574% of slider travel and
    // one LevelStep keypress moved 653 ADU -- overshooting the whole useful range in a single
    // press, with no practical way to dial it back by hand. Mapping onto the robust range
    // instead puts that same window across ~50% of slider travel at ~7 ADU per keypress.
    private double _stretchMin, _stretchMax;
    private double _zScaleLo, _zScaleHi;   // precomputed at load; used by AutoStretch

    private bool _suppressStretchRender;   // true while auto-stretch sets both levels at once

    // Display colormap (issue #13): a 256-entry lookup per channel, rebuilt when SelectedColormap
    // changes. Applied only to the on-screen bitmap -- pixel values and photometry are untouched.
    private byte[] _lutR = new byte[256], _lutG = new byte[256], _lutB = new byte[256];
    private bool _suppressProfileSync;     // true while SyncProfileTextFromResolved is pushing loaded/resolved values into the Text properties
    private bool _suppressGeometrySync;    // true while SyncGeometryTextFromCurrent is pushing centroid/drag-derived values into the Text properties
    private FitsHeader _header = new(new());
    private WcsSolution? _wcs;   // null when the frame carries no usable TAN solution
    private string? _currentFilePath;
    private readonly CameraProfile _profile;

    // Directory sequence playback -- a single opened file is just a length-1 "sequence".
    private List<string> _sequenceFiles = [];
    private int _currentFrameIndex;
    private bool _suppressFrameSliderSync;
    private CancellationTokenSource? _frameSliderDebounceCts;
    private DispatcherTimer? _playTimer;
    private (double X, double Y)? _apertureCenter;
    private double _apertureRadius = 12.0;
    private double _annulusInner = 18.0;
    private double _annulusOuter = 28.0;

    public MainWindowViewModel()
    {
        DiagnosticsLog.Log($"[App] FluxLab v{AppVersion.Version} started.");
        MigrateLegacyProfiles();   // must run before either load below
        _profile = LoadProfile();
        _library = LoadLibrary();
        foreach (var p in _library) ProfileNames.Add(p.Name);
        DiagnosticsLog.Log($"[App] Loaded {_library.Count} saved camera profile(s).");
        SyncProfileTextFromResolved();
        SyncGeometryTextFromCurrent();
        (_lutR, _lutG, _lutB) = Colormaps.BuildLut(SelectedColormap);

        // #18: default to the last-used named profile. If the remembered name still exists in the
        // library, select it and apply its values so the dropdown and the active profile agree on
        // startup, instead of opening with nothing selected.
        var lastName = ReadLastProfileName();
        if (lastName is not null && _library.Any(x => x.Name == lastName))
        {
            SelectedProfileName = lastName;
            LoadSelectedProfile();
            DiagnosticsLog.Log($"[App] Restored last-used camera profile '{lastName}'.");
        }

        // #32: restore a profile lock. The locked name wins over the last-used one.
        var lockedName = ReadTextFile(LockedProfilePath);
        if (lockedName is not null)
        {
            if (_library.Any(x => x.Name == lockedName))
            {
                SelectedProfileName = lockedName;
                ProfileLocked = true;   // OnProfileLockedChanged loads + locks it
                DiagnosticsLog.Log($"[App] Restored locked camera profile '{lockedName}'.");
            }
            else WriteTextFile(LockedProfilePath, null);   // locked profile was deleted
        }
    }

    // ── #32 profile lock ─────────────────────────────────────────────────────────────────────────
    /// <summary>When true, the locked named profile's Gain / ADU scale / Full well are used for every
    /// frame opened, whatever its FITS header says. When false, the header fills them in (the
    /// behaviour before 3.0.0).</summary>
    [ObservableProperty] private bool _profileLocked;
    private string? _lockedProfileName;
    [ObservableProperty] private string _profileLockStatusText = "";

    partial void OnProfileLockedChanged(bool value)
    {
        if (value)
        {
            var p = _library.FirstOrDefault(x => x.Name == SelectedProfileName);
            if (p is null)
            {
                ProfileLocked = false;   // re-enters with false and clears the status, so set it after
                ProfileLockStatusText = "Choose a saved profile first, then lock it.";
                return;
            }
            _lockedProfileName = p.Name;
            WriteTextFile(LockedProfilePath, p.Name);
            LoadSelectedProfile();   // applies it with the locked labels
            DiagnosticsLog.Log($"[UI] Locked camera profile '{p.Name}'.");
        }
        else
        {
            var was = _lockedProfileName;
            _lockedProfileName = null;
            WriteTextFile(LockedProfilePath, null);
            ProfileLockStatusText = "";
            // Back to header-driven values for the frame on screen.
            if (_pixels.Length > 0)
            {
                ResolveCameraForCurrentFrame();
                SyncProfileTextFromResolved();
                SaveProfile();
                Recompute();
            }
            if (was is not null) DiagnosticsLog.Log($"[UI] Unlocked camera profile '{was}'.");
        }
    }

    private string LockLabel => $"locked profile '{_lockedProfileName}'";

    /// <summary>Gain / ADU scale / Full well for the frame now in _pixels/_header: from the locked
    /// profile when locked (#32), otherwise resolved from the header and pixels.</summary>
    private void ResolveCameraForCurrentFrame()
    {
        if (ProfileLocked && _library.FirstOrDefault(x => x.Name == _lockedProfileName) is { } lp)
        {
            CameraProfileResolver.ApplyLockedProfile(_profile, lp.GainEPerAdu, lp.AduScale, lp.FullWellElectrons, _header, LockLabel,
                                                     lp.ReadNoiseElectrons);
            var egain = _header.GetDouble("EGAIN");
            ProfileLockStatusText = egain is double eg && lp.GainEPerAdu is double pg && Math.Abs(eg - pg) > 1e-3 * pg
                ? $"Locked: this file's EGAIN ({eg:G6}) is ignored; using {pg:G6}."
                : $"Locked to '{lp.Name}'. File headers won't change Gain, ADU scale or Full well.";
            return;
        }
        var aduNote = CameraProfileResolver.ResolveAduScale(_profile, _header, _pixels, _width, _height);
        if (aduNote is not null) DiagnosticsLog.Log($"[ADU scale] {aduNote}");
        CameraProfileResolver.ResolveGain(_profile, _header);
        CameraProfileResolver.ResolveFullWell(_profile, _header);   // depends on both of the above
    }

    private static string? ReadTextFile(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path)) return null;
            var t = System.IO.File.ReadAllText(path).Trim();
            return t.Length == 0 ? null : t;
        }
        catch (Exception ex) { DiagnosticsLog.LogException($"Reading {System.IO.Path.GetFileName(path)}", ex); return null; }
    }

    private static void WriteTextFile(string path, string? text)
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppDataDir);
            if (string.IsNullOrWhiteSpace(text)) { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); }
            else System.IO.File.WriteAllText(path, text);
        }
        catch (Exception ex) { DiagnosticsLog.LogException($"Writing {System.IO.Path.GetFileName(path)}", ex); }
    }

    private static string? ReadLastProfileName()
    {
        try
        {
            if (!System.IO.File.Exists(LastProfilePath)) return null;
            var name = System.IO.File.ReadAllText(LastProfilePath).Trim();
            return name.Length == 0 ? null : name;
        }
        catch (Exception ex) { DiagnosticsLog.LogException("Reading last-used profile name", ex); return null; }
    }

    private static void SaveLastProfileName(string? name)
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppDataDir);
            if (string.IsNullOrWhiteSpace(name)) { if (System.IO.File.Exists(LastProfilePath)) System.IO.File.Delete(LastProfilePath); }
            else System.IO.File.WriteAllText(LastProfilePath, name);
        }
        catch (Exception ex) { DiagnosticsLog.LogException("Saving last-used profile name", ex); }
    }

    /// <summary>Saved camera setups the user can pick from, e.g. "ASI183MM Pro - gain 111" --
    /// complements (doesn't replace) the automatic last-used persistence above. Kept as a plain
    /// ObservableCollection, not [ObservableProperty]: the ComboBox reacts to its own
    /// Add/Remove/collection-changed notifications directly.</summary>
    public ObservableCollection<string> ProfileNames { get; } = [];

    [ObservableProperty] private string? _selectedProfileName;
    [ObservableProperty] private string _saveAsNameText = "";

    private static List<NamedCameraProfile> LoadLibrary()
    {
        try { return CameraProfileLibrary.LoadFromJson(LibraryPath); }
        catch (Exception ex) { DiagnosticsLog.LogException("Loading camera profile library", ex); return []; }
    }

    private void SaveLibrary()
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppDataDir);
            CameraProfileLibrary.SaveToJson(LibraryPath, _library);
        }
        catch (Exception ex) { DiagnosticsLog.LogException("Saving camera profile library", ex); }
    }

    [RelayCommand]
    private void LoadSelectedProfile()
    {
        var p = _library.FirstOrDefault(x => x.Name == SelectedProfileName);
        if (p is null) return;

        // #32: loading a different profile while locked moves the lock to it.
        if (ProfileLocked && _lockedProfileName != p.Name)
        {
            _lockedProfileName = p.Name;
            WriteTextFile(LockedProfilePath, p.Name);
            DiagnosticsLog.Log($"[UI] Lock moved to camera profile '{p.Name}'.");
        }

        _profile.TargetElectrons = p.TargetElectrons;
        if (ProfileLocked)
        {
            ResolveCameraForCurrentFrame();   // applies p with the locked labels
            SyncProfileTextFromResolved();
            SaveProfile();
            SaveAsNameText = p.Name;
            SaveLastProfileName(p.Name);
            Recompute();
            DiagnosticsLog.Log($"[UI] Loaded locked profile '{p.Name}': gain {GainText}, ADU scale {AduScaleText}, "
                             + $"full well {FullWellText} ({FullWellSourceText}).");
            return;
        }

        _profile.GainEPerAdu = p.GainEPerAdu;
        _profile.AduScale = p.AduScale;
        _profile.ReadNoiseElectrons = p.ReadNoiseElectrons;
        _profile.GainSource = "manual entry";
        _profile.AduScaleSource = "manual entry";

        _profile.FullWellElectrons = p.FullWellElectrons;
        if (p.FullWellElectrons is not null)
        {
            _profile.FullWellSource = "manual entry";   // the profile carries an explicit value
        }
        else
        {
            // The profile deliberately leaves full well blank so it auto-derives per frame (e.g. a
            // camera where the ADC ceiling, not the pixel well, sets saturation). Re-derive for the
            // currently-open frame; leave it blank if nothing is loaded. Without this, switching
            // from a profile that HAD a full well left the previous camera's value in place.
            _profile.FullWellSource = "";
            if (_pixels.Length > 0)
                CameraProfileResolver.ResolveFullWell(_profile, _header);
        }

        SyncProfileTextFromResolved();
        SaveProfile();
        SaveAsNameText = p.Name;
        SaveLastProfileName(p.Name);   // #18: remember as the last-used profile
        Recompute();
        DiagnosticsLog.Log($"[UI] Loaded profile '{p.Name}': gain {GainText}, ADU scale {AduScaleText}, "
                         + $"full well {FullWellText} ({FullWellSourceText}).");
    }

    [RelayCommand]
    private void SaveAsProfile()
    {
        var name = SaveAsNameText.Trim();
        if (name.Length == 0) return;

        var existing = _library.FirstOrDefault(x => x.Name == name);
        var entry = existing ?? new NamedCameraProfile { Name = name };
        entry.GainEPerAdu = _profile.GainEPerAdu;
        entry.AduScale = _profile.AduScale;
        entry.FullWellElectrons = _profile.FullWellElectrons;
        entry.ReadNoiseElectrons = _profile.ReadNoiseElectrons;
        entry.TargetElectrons = _profile.TargetElectrons;

        if (existing is null)
        {
            _library.Add(entry);
            ProfileNames.Add(name);
        }
        SaveLibrary();
        SelectedProfileName = name;
        SaveLastProfileName(name);   // #18: a freshly saved profile becomes the last-used one
        DiagnosticsLog.Log($"[UI] Saved profile '{name}' (gain {GainText}, ADU scale {AduScaleText}, "
                         + $"full well {FullWellText}, target {TargetElectronsText}).");
    }

    [RelayCommand]
    private void DeleteSelectedProfile()
    {
        var p = _library.FirstOrDefault(x => x.Name == SelectedProfileName);
        if (p is null) return;
        _library.Remove(p);
        ProfileNames.Remove(p.Name);
        SaveLibrary();
        if (ReadLastProfileName() == p.Name) SaveLastProfileName(null);   // #18: don't point at a deleted profile
        if (_lockedProfileName == p.Name) ProfileLocked = false;          // #32: can't stay locked to a deleted profile
        SelectedProfileName = null;
        DiagnosticsLog.Log($"[UI] Deleted profile '{p.Name}'.");
    }

    /// <summary>Gain/ADU-scale/Full-well/Target-electrons persisted across app restarts --
    /// the same CameraProfile JSON format Core exposes for eventual NINA-plugin sharing (see
    /// PhotometryEngine's design notes), used here just to remember the desktop app's own
    /// last-entered values.</summary>
    private static CameraProfile LoadProfile()
    {
        try
        {
            if (System.IO.File.Exists(ProfilePath))
                return CameraProfile.LoadFromJson(ProfilePath);
        }
        catch (Exception ex)
        {
            // Corrupt or unreadable profile file -- fall back to defaults rather than crash.
            DiagnosticsLog.LogException("Loading camera profile", ex);
        }
        return new CameraProfile();
    }

    private void SaveProfile()
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppDataDir);
            _profile.SaveToJson(ProfilePath);
        }
        catch (Exception ex) { DiagnosticsLog.LogException("Saving camera profile", ex); }
    }

    [ObservableProperty] private Bitmap? _displayImage;

    // Colormap selector (issue #13). Display-only; grayscale is the default and the identity map.
    public System.Collections.Generic.IReadOnlyList<string> ColormapNames { get; } = Colormaps.Names;
    [ObservableProperty] private string _selectedColormap = "Gray";

    partial void OnSelectedColormapChanged(string value)
    {
        (_lutR, _lutG, _lutB) = Colormaps.BuildLut(value);
        if (_pixels.Length > 0) RenderImage();
        DiagnosticsLog.Log($"[UI] Colormap -> {value}.");
    }
    [ObservableProperty] private string _fileNameText = "No file loaded";
    [ObservableProperty] private string _instructionText = "Open a FITS file, then click a star to place an aperture.";
    [ObservableProperty] private double _zoomScale = 1.0;

    // Histogram / stretch. Fractions of [_stretchMin, _stretchMax] (the robust display range
    // computed at load -- see the field declarations above for why this is not the raw data range).
    [ObservableProperty] private Bitmap? _histogramImage;
    [ObservableProperty] private double _blackLevel = 0.0;
    [ObservableProperty] private double _whiteLevel = 1.0;

    // Aperture/annulus overlay geometry (image pixel coords -- the view applies the same zoom
    // transform to the overlay canvas as the image itself, so these don't need to know the
    // current zoom level).
    [ObservableProperty] private bool _apertureVisible;
    [ObservableProperty] private double _apertureLeft, _apertureTop, _apertureSize;
    [ObservableProperty] private double _annulusInnerLeft, _annulusInnerTop, _annulusInnerSize;
    [ObservableProperty] private double _annulusOuterLeft, _annulusOuterTop, _annulusOuterSize;

    // Manual aperture/annulus size entry -- mirrors Python's old "Geometry (pixels)" spinbox
    // fields. Editing any of these (by typing or via the NumericUpDown's spinner arrows)
    // re-renders the overlay and recomputes photometry immediately, without moving the aperture
    // center or re-running auto-centroid.
    [ObservableProperty] private decimal? _apertureRadiusValue;
    [ObservableProperty] private decimal? _annulusInnerValue;
    [ObservableProperty] private decimal? _annulusOuterValue;

    // Directory sequence playback
    [ObservableProperty] private string _frameLabelText = "Frame: -/-";
    [ObservableProperty] private int _frameSliderValue;
    [ObservableProperty] private int _frameSliderMaximum;
    [ObservableProperty] private bool _hasSequence;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string _playButtonGlyph = "▶";   // ▶

    // Gain & Scaling
    [ObservableProperty] private string _gainText = "";
    [ObservableProperty] private string _aduScaleText = "";
    [ObservableProperty] private string _fullWellText = "";
    [ObservableProperty] private string _targetElectronsText = "100000";

    // Results
    [ObservableProperty] private string _centerText = "—";
    [ObservableProperty] private string _apertureCountText = "—";
    [ObservableProperty] private string _skyMedianText = "—";
    [ObservableProperty] private string _skySigmaText = "—";
    [ObservableProperty] private string _peakText = "—";
    [ObservableProperty] private string _exposureText = "—";
    [ObservableProperty] private string _aduScaleSourceText = "—";
    [ObservableProperty] private string _gainSourceText = "—";

    // ---- #36: photometry pane tabs ----

    [ObservableProperty] private int _rightTabIndex = ReadRightTab();
    partial void OnRightTabIndexChanged(int value)
    {
        try { System.IO.Directory.CreateDirectory(AppDataDir); System.IO.File.WriteAllText(RightTabPath, value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        catch (Exception ex) { DiagnosticsLog.Log($"[Tabs] couldn't save the selected tab: {ex.Message}"); }
    }
    private static int ReadRightTab()
    {
        try
        {
            return System.IO.File.Exists(RightTabPath)
                && int.TryParse(System.IO.File.ReadAllText(RightTabPath).Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int i)
                && i is >= 0 and <= 2 ? i : 0;
        }
        catch { return 0; }   // an unreadable preference just means the default tab
    }

    /// <summary>#36: something on the Camera tab needs a look; shown as a mark on its header so a
    /// hidden tab can't hide it.</summary>
    [ObservableProperty] private bool _cameraNeedsAttention;
    [ObservableProperty] private string _cameraAttentionText = "";
    partial void OnGainSourceTextChanged(string value) => UpdateCameraAttention();
    partial void OnProfileLockStatusTextChanged(string value) => UpdateCameraAttention();
    private void UpdateCameraAttention()
    {
        string why =
            string.IsNullOrWhiteSpace(GainText) ? "No gain is set, so electrons can't be computed. Enter Gain below or load a profile."
          : GainSourceText.StartsWith("carried over", StringComparison.Ordinal) ? "This file has no EGAIN: the gain is carried over from the previous file. Check it matches the camera and gain setting."
          : ProfileLockStatusText.StartsWith("Locked: this file's EGAIN", StringComparison.Ordinal) ? ProfileLockStatusText
          : ProfileLockStatusText.StartsWith("Choose", StringComparison.Ordinal) ? ProfileLockStatusText
          : "";
        CameraAttentionText = why;
        CameraNeedsAttention = why.Length > 0;
        // The tab header doesn't re-measure when a child appears, so the badge keeps its space and
        // fades instead of being shown and hidden (a shown-late badge rendered half clipped).
        CameraBadgeOpacity = CameraNeedsAttention ? 1.0 : 0.0;
    }
    [ObservableProperty] private double _cameraBadgeOpacity;
    /// <summary>#31: electrons per stored pixel unit (Gain / ADU scale), shown beside Gain and ADU
    /// scale so it matches the single gain number VariLab shows.</summary>
    [ObservableProperty] private string _effectiveGainText = "—";
    /// <summary>Read noise (e-) at this gain, from the camera maker's chart. Blank = assume 2 e-.</summary>
    [ObservableProperty] private string _readNoiseText = "";
    [ObservableProperty] private string _fullWellSourceText = "—";
    [ObservableProperty] private string _colorFilterText = "—";
    [ObservableProperty] private string _wcsStatusText = "—";
    [ObservableProperty] private string _cursorText = "";
    [ObservableProperty] private string _apertureRaDecText = "—";

    /// <summary>Live X/Y + ADU under the cursor, with RA/Dec when the frame is plate solved.
    /// Called on every pointer move over the image.</summary>
    public void UpdateCursorReadout(double x, double y)
    {
        if (_pixels.Length == 0 || x < 0 || y < 0 || x >= _width || y >= _height)
        {
            CursorText = "";
            return;
        }

        int ix = (int)x, iy = (int)y;
        float v = _pixels[iy * _width + ix];
        string s = $"X {ix}  Y {iy}   {v:N0} ADU";

        if (_wcs is not null)
        {
            var (ra, dec) = _wcs.PixelToWorld(x, y);
            s += $"   {WcsSolution.FormatRa(ra)}  {WcsSolution.FormatDec(dec)}";
        }
        CursorText = s;
    }

    private void UpdateApertureRaDec()
    {
        if (_wcs is null || _apertureCenter is null) { ApertureRaDecText = "—"; return; }
        var (ra, dec) = _wcs.PixelToWorld(_apertureCenter.Value.X, _apertureCenter.Value.Y);
        ApertureRaDecText = $"{WcsSolution.FormatRa(ra)}  {WcsSolution.FormatDec(dec)}";
    }

    // ---- Find Target by name (VSX / NEA / SIMBAD -> WCS -> aperture) ----

    [ObservableProperty] private string _targetNameText = "";

    /// <summary>#35: "Search in" choices (Auto routes by the identifier's form). Session only:
    /// a forced catalogue left over from an earlier session would make names "not found".</summary>
    public string[] TargetCatalogNames { get; } = TargetResolverService.CatalogNames;
    [ObservableProperty] private int _targetCatalogIndex;
    private TargetResolverService.TargetCatalog SelectedTargetCatalog =>
        (TargetResolverService.TargetCatalog)Math.Clamp(TargetCatalogIndex, 0, TargetCatalogNames.Length - 1);
    [ObservableProperty] private string _targetStatusText = "";
    [ObservableProperty] private IBrush _targetStatusColor = StatusNeutral;
    [ObservableProperty] private bool _isResolvingTarget;

    /// <summary>The OBJECT value this class last auto-filled into TargetNameText. Kept so the next
    /// file can refill the box without silently overwriting a name the user typed themselves --
    /// only an empty box or one still holding the previous file's OBJECT gets replaced.</summary>
    private string _seededTargetName = "";

    private void SeedTargetNameFromHeader()
    {
        string obj = _header.Get("OBJECT").Trim();
        if (obj.Length == 0) return;
        if (TargetNameText.Trim().Length == 0 || TargetNameText.Trim() == _seededTargetName)
        {
            TargetNameText = obj;
            _seededTargetName = obj;
        }
    }

    private void SetTargetStatus(string message, IBrush color)
    {
        TargetStatusText = message;
        TargetStatusColor = color;
    }

    /// <summary>
    /// Resolves the typed target name to RA/Dec, converts that through the frame's WCS to a pixel
    /// position, and places the aperture there (re-centroiding and auto-sizing exactly as a manual
    /// click does, so the measurement path is identical -- resolution only supplies the seed).
    /// </summary>
    [RelayCommand]
    private async Task FindTargetAsync()
    {
        string name = TargetNameText.Trim();
        if (name.Length == 0) { SetTargetStatus("Type a target name first.", StatusWarn); return; }
        if (_pixels.Length == 0) { SetTargetStatus("Open a FITS file first.", StatusWarn); return; }
        if (_wcs is null)
        {
            SetTargetStatus("This frame has no WCS -- a name can't be turned into a pixel position. "
                          + "Plate solve it first.", StatusWarn);
            return;
        }

        IsResolvingTarget = true;
        try
        {
            var progress = new Progress<string>(m => SetTargetStatus(m, StatusNeutral));
            var attempt = await TargetResolverService.ResolveAsync(name, SelectedTargetCatalog, progress);
            var hit = attempt.Hit;

            if (hit is null)
            {
                SetTargetStatus($"'{name}' not found in {attempt.Tried}. "
                              + (SelectedTargetCatalog == TargetResolverService.TargetCatalog.Auto
                                    ? "You can pick another catalogue in Search in (ExoFOP-TESS knows most stars by name). " : "")
                              + "See Tools > Diagnostics for what each service returned.", StatusWarn);
                return;
            }

            // Propagate the catalogue position to this frame's own epoch. Each source quotes its
            // coordinates at a different reference epoch (see ResolveResult) -- on TOI-4479 this
            // step moves the seed from 6.75 px off the star, right at the edge of the centroid
            // search window, to 1.95 px well inside it.
            double ra = hit.Ra, dec = hit.Dec;
            string pmNote;
            double? frameEpoch = Astrometry.TryGetObservationEpochJyear(_header);

            // #27: proper motion from the target's own Gaia DR3 counterpart (VariLab #61 method).
            // The catalogue star stays the anchor -- it is only shifted by Gaia's PM, never moved
            // to the Gaia position -- so a mismatch can't relocate the target. Falls back to the
            // catalogue's own PM (NEA/SIMBAD) when Gaia has no match or no PM.
            double? pmRaUse = hit.PmRaMasPerYr, pmDecUse = hit.PmDecMasPerYr;
            string pmFrom = hit.Source;
            string gaiaNote = "";
            if (frameEpoch is not null && !hit.TypedPosition)
            {
                SetTargetStatus($"Found {hit.MatchedName} ({hit.Source}) -- checking Gaia DR3 for its proper motion…", StatusNeutral);
                var cone = await GaiaProperMotionService.ConeAsync(hit.Ra, hit.Dec);
                var m = cone is null ? null : GaiaTargetMatch.Match(cone, hit.Ra, hit.Dec, hit.EpochJyear, hit.Mag);
                if (m is { } gm && gm.Source.PmRa is double gpr && gm.Source.PmDec is double gpd)
                {
                    pmRaUse = gpr; pmDecUse = gpd; pmFrom = "Gaia DR3";
                    DiagnosticsLog.Log($"[FindTarget] Gaia DR3 {gm.Source.SourceId}: G={gm.Source.GMag:F2}, "
                                     + $"{gm.SepArcsec:F2}\" from the catalogue position at J{hit.EpochJyear:F1}, "
                                     + $"pm=({gpr:F2}, {gpd:F2}) mas/yr"
                                     + (hit.Mag is double cm ? $"; catalogue {hit.MagBand} {cm:F2}" : ""));
                }
                else
                {
                    gaiaNote = cone is null ? " (Gaia DR3 unreachable)"
                             : m is null ? " (no Gaia DR3 match)" : " (Gaia DR3 match has no proper motion)";
                    DiagnosticsLog.Log($"[FindTarget] Gaia DR3: {gaiaNote.Trim(' ', '(', ')')} -- "
                                     + $"falling back to {hit.Source}'s proper motion ({(hit.PmRaMasPerYr is null ? "none" : "listed")}).");
                }
            }

            if (hit.TypedPosition)
            {
                // #35: a typed position is used exactly as entered -- its epoch is unknown, so
                // shifting it by a proper motion could only move it off a star that is there.
                pmNote = "used as typed, no proper-motion correction";
            }
            else if (pmRaUse is { } pmRa && pmDecUse is { } pmDec && frameEpoch is { } epoch)
            {
                (ra, dec) = Astrometry.ApplyProperMotion(ra, dec, pmRa, pmDec, hit.EpochJyear, epoch);
                double shift = GaiaTargetMatch.SeparationArcsec(hit.Ra, hit.Dec, ra, dec);
                pmNote = $"proper motion from {pmFrom}{gaiaNote}, J{hit.EpochJyear:F1} -> {epoch:F2}, {shift:F1}\"";
            }
            else if (frameEpoch is null)
            {
                pmNote = $"J{hit.EpochJyear:F1} position, no proper-motion correction "
                       + "(frame has no DATE-OBS)";
            }
            else
            {
                pmNote = $"J{hit.EpochJyear:F1} position, no proper-motion correction "
                       + $"({hit.Source} lists none{gaiaNote})";
            }

            var (px, py) = _wcs.WorldToPixel(ra, dec);
            string coords = $"{WcsSolution.FormatRa(ra)} {WcsSolution.FormatDec(dec)}";

            if (px < 0 || py < 0 || px >= _width || py >= _height)
            {
                // Report how far outside, in pixels -- a near miss (a few px off an edge) reads
                // very differently from a wrong field entirely, and the number distinguishes them.
                double dx = px < 0 ? -px : (px >= _width ? px - (_width - 1) : 0);
                double dy = py < 0 ? -py : (py >= _height ? py - (_height - 1) : 0);
                SetTargetStatus($"{hit.MatchedName} ({hit.Source}) is at {coords}, which falls "
                              + $"outside this frame -- {Math.Max(dx, dy):F0} px past the edge "
                              + $"(x={px:F1}, y={py:F1} in a {_width}x{_height} image).", StatusWarn);
                DiagnosticsLog.Log($"[FindTarget] '{name}' -> {hit.MatchedName} at {coords} maps to "
                                 + $"x={px:F2}, y={py:F2}, outside {_width}x{_height}.");
                return;
            }

            // A catalogue seed carries more positional error than a mouse click, so the peak search
            // is widened -- in arcsec, since that's the unit the error is actually budgeted in,
            // which keeps it sensible across wildly different plate scales (at 0.27"/px this is
            // ~22 px; on a 1.46"/px MObs frame the floor of 6 px already covers 8.7").
            const double SeedSearchArcsec = 6.0;
            int searchPx = (int)Math.Round(SeedSearchArcsec / Math.Max(_wcs.PixelScaleArcsec, 1e-6));
            searchPx = Math.Clamp(searchPx, 6, 25);

            bool centroided = PlaceApertureAt(px, py, searchPx);

            string note;
            IBrush color;
            if (!centroided)
            {
                note = "no star-like signal within " + $"{searchPx} px -- aperture placed at the "
                     + "catalogue position with its existing geometry";
                color = StatusWarn;
            }
            else
            {
                // Always report how far the lock moved from the catalogue position. This is the one
                // number that distinguishes a correct lock from a snap onto the wrong star, so it's
                // shown every time rather than only when something looks wrong.
                var c = _apertureCenter!.Value;
                double moved = Math.Sqrt((c.X - px) * (c.X - px) + (c.Y - py) * (c.Y - py));
                double movedArcsec = moved * _wcs.PixelScaleArcsec;
                note = $"locked on a star {moved:F1} px ({movedArcsec:F2}\") away and auto-sized";
                // Past ~3" the lock is far enough from the catalogue position to be a different
                // star rather than residual astrometric error, so it's flagged for a look.
                color = movedArcsec <= 3.0 ? StatusOk : StatusWarn;
                if (movedArcsec > 3.0) note += " -- check this is the right star";
            }

            SetTargetStatus($"{hit.MatchedName} ({hit.Source}) at {coords}, {pmNote}. "
                          + $"Frame position x={px:F1}, y={py:F1}; {note}.", color);
            DiagnosticsLog.Log($"[FindTarget] '{name}' -> {hit.MatchedName} ({hit.Source}) {coords} "
                             + $"[{pmNote}] -> x={px:F2}, y={py:F2}; searchPx={searchPx}, "
                             + $"centroided={centroided}"
                             + (centroided ? $", center=({_apertureCenter!.Value.X:F2}, {_apertureCenter!.Value.Y:F2})" : ""));
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogException($"Finding target '{name}'", ex);
            SetTargetStatus($"Lookup failed: {ex.Message}", StatusWarn);
        }
        finally
        {
            IsResolvingTarget = false;
        }
    }

    // ---- Plate solve (drives an installed StarFix headlessly) ----

    [ObservableProperty] private bool _isSolving;
    [ObservableProperty] private string _solveStatusText = "";
    [ObservableProperty] private IBrush _solveStatusColor = StatusNeutral;

    private void SetSolveStatus(string message, IBrush color)
    {
        SolveStatusText = message;
        SolveStatusColor = color;
    }

    /// <summary>
    /// Plate-solves the displayed frame by shelling out to an installed StarFix's solver, then
    /// re-reads the freshly-written WCS so the cursor RA/Dec, the WCS row and the aperture's sky
    /// position light up. StarFix is a directed solver, so it needs a position hint: the frame's
    /// own RA/DEC header keywords when present, otherwise the name in the Find Target box (resolved
    /// to coordinates). Solves in place -- the WCS is written straight into the file, like ASTAP.
    /// </summary>
    [RelayCommand]
    private async Task SolveAsync()
    {
        // #16: wipe the previous solve's status the instant a new solve is initiated, so a stale
        // "Solved (RMS ...)" or error line never lingers next to a fresh attempt.
        SetSolveStatus("—", StatusNeutral);

        if (_pixels.Length == 0 || _currentFilePath is null)
        {
            SetSolveStatus("Open a FITS file first.", StatusWarn);
            return;
        }

        var cfg = SolverConfig.Load();
        bool useAstap = string.Equals(cfg.PreferredSolver, "ASTAP", StringComparison.OrdinalIgnoreCase);

        // Locate the chosen backend. StarFix needs its solver + Gaia catalog; ASTAP needs only its
        // own executable (its star database lives beside it).
        string? astapExe = null;
        SolverLocatorService.Location loc = new(null, null);
        if (useAstap)
        {
            astapExe = SolverLocatorService.FindAstapExe(cfg);
            if (astapExe is null || !System.IO.File.Exists(astapExe))
            {
                SetSolveStatus("ASTAP wasn't found. Install ASTAP (with a star database), or set its "
                             + "path in Tools > Plate Solver.", StatusWarn);
                return;
            }
        }
        else
        {
            loc = SolverLocatorService.Locate(cfg);
            if (!loc.SolverFound)
            {
                SetSolveStatus("StarFix's solver wasn't found. Install StarFix, set its path in "
                             + "Tools > Plate Solver, or switch the solver to ASTAP there.", StatusWarn);
                return;
            }
            if (!loc.CatalogFound)
            {
                SetSolveStatus("StarFix's Gaia catalog wasn't found. Download it in StarFix, or set its "
                             + "path in Tools > Plate Solver.", StatusWarn);
                return;
            }
        }

        // Position hint: prefer the header's own RA/DEC, else resolve the Find Target name. StarFix
        // is a directed solver and REQUIRES a hint; ASTAP can solve without one (just slower), so a
        // missing hint is only fatal for StarFix.
        double? raHint = null, decHint = null;
        bool headerHasPosition = _header.GetDouble("RA") is not null && _header.GetDouble("DEC") is not null;
        if (!headerHasPosition)
        {
            string name = TargetNameText.Trim();
            if (name.Length == 0)
            {
                if (!useAstap)
                {
                    SetSolveStatus("This frame has no RA/DEC in its header, so StarFix has no "
                                 + "starting point. Type the target name in the Find Target box below, "
                                 + "then press Plate Solve again (not Find).", StatusWarn);
                    return;
                }
                // ASTAP: proceed with no hint (blind solve within the FOV).
            }
            else
            {
                SetSolveStatus($"No header position -- resolving '{name}' for a solve hint…", StatusNeutral);
                var hit = (await TargetResolverService.ResolveAsync(name, SelectedTargetCatalog)).Hit;
                if (hit is null)
                {
                    if (!useAstap)
                    {
                        SetSolveStatus($"No header position and '{name}' didn't resolve, so there's no "
                                     + "solve hint. See Tools > Diagnostics.", StatusWarn);
                        return;
                    }
                    // ASTAP: proceed blind.
                }
                else { raHint = hit.Ra; decHint = hit.Dec; }
            }
        }

        IsSolving = true;
        SetSolveStatus(useAstap ? "Plate solving with ASTAP…" : "Plate solving with StarFix…", StatusNeutral);
        try
        {
            string path = _currentFilePath;
            PlateSolveService.SolveResult result;
            if (useAstap)
            {
                int shorterDim = Math.Min(_width, _height);
                result = await PlateSolveService.SolveWithAstapAsync(
                    path, astapExe!,
                    string.IsNullOrWhiteSpace(cfg.AstapCatalogDir) ? null : cfg.AstapCatalogDir,
                    raHint, decHint, cfg.AstapPixelScaleArcsec, shorterDim,
                    radiusDeg: 0.5, CancellationToken.None);
            }
            else
            {
                result = await PlateSolveService.SolveAsync(
                    path, raHint, decHint, loc.SolverExe!, loc.CatalogDir!, radiusDeg: 0.5, CancellationToken.None);
            }

            if (!result.Ok)
            {
                SetSolveStatus(result.Message, StatusWarn);
                return;
            }

            // Solved in place: pixels are untouched, only header WCS cards were added, so re-read
            // just the header and refresh the WCS-derived readouts -- no need to reload the image.
            if (path == _currentFilePath)
            {
                _header = FitsHeader.Read(path);
                _wcs = WcsSolution.TryParse(_header);
                WcsStatusText = _wcs is null
                    ? "not plate solved"
                    : $"TAN{(_wcs.HasSip ? " + SIP" : "")}, {_wcs.PixelScaleArcsec:F3}\"/px";
                UpdateApertureRaDec();
                CursorText = "";
            }

            SetSolveStatus(_wcs is not null ? result.Message
                : result.Message + " (but the written WCS didn't parse back -- see Diagnostics).",
                _wcs is not null ? StatusOk : StatusWarn);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogException($"Plate solving {_currentFilePath}", ex);
            SetSolveStatus($"Solve failed: {ex.Message}", StatusWarn);
        }
        finally
        {
            IsSolving = false;
        }
    }

    [ObservableProperty] private string _totalElectronsText = "—";
    [ObservableProperty] private string _precisionText = "—";

    // Exposure Meter
    [ObservableProperty] private string _meterStateText = "—";
    [ObservableProperty] private string _meterDetailText = "";
    [ObservableProperty] private string _meterRecommendationText = "";
    [ObservableProperty] private IBrush _meterColor = TextFg;

    // Graphical meter bars: fill 0-100, colour by zone, plus a text label. Saturation = peak vs full
    // well (green<70 / amber 70-85 / red>=85, tick at 85). Signal = electrons vs target as a % of
    // target (amber<70 / green>=70, tick at 70 = 0.7x target).
    [ObservableProperty] private double _satBarValue;
    [ObservableProperty] private IBrush _satBarBrush = StatusNeutral;
    [ObservableProperty] private string _satBarLabel = "—";
    [ObservableProperty] private double _signalBarValue;
    [ObservableProperty] private IBrush _signalBarBrush = StatusNeutral;
    [ObservableProperty] private string _signalBarLabel = "—";

    // Nord palette (#28), the same values as App.axaml's BrushOk / BrushWarn / BrushErr.
    private static readonly IBrush BarGreen = new SolidColorBrush(Color.Parse("#a3be8c"));
    private static readonly IBrush BarAmber = new SolidColorBrush(Color.Parse("#ebcb8b"));
    private static readonly IBrush BarRed   = new SolidColorBrush(Color.Parse("#bf616a"));
    private static readonly IBrush BarBlue  = new SolidColorBrush(Color.Parse("#81a1c1"));
    /// <summary>Status-line colours: neutral (hint grey), attention (Nord yellow), success (Nord green).</summary>
    private static readonly IBrush StatusNeutral = new SolidColorBrush(Color.Parse("#8892a0"));
    private static readonly IBrush StatusWarn    = new SolidColorBrush(Color.Parse("#ebcb8b"));
    private static readonly IBrush StatusOk      = new SolidColorBrush(Color.Parse("#a3be8c"));
    private static readonly IBrush TextFg        = new SolidColorBrush(Color.Parse("#eceff4"));

    // Exposure planner (v2.3.0): set-once advice for unattended sequences. Headline = the
    // recommended exposure; detail = the risk at best-case seeing.
    [ObservableProperty] private string _plannerHeadlineText = "Open a frame and measure a star.";
    [ObservableProperty] private string _plannerDetailText = "";
    [ObservableProperty] private IBrush _plannerColor = StatusNeutral;
    // Mode toggle: two radio buttons bound to these (Margin is the default). Setting either updates
    // the profile and recomputes.
    [ObservableProperty] private bool _plannerMarginMode = true;
    [ObservableProperty] private bool _plannerBestSeeingMode;
    // Settings fields (bound to text boxes), persisted in the camera profile.
    [ObservableProperty] private string _plannerMarginText = "1.5";
    [ObservableProperty] private string _plannerBestSeeingText = "2.0";
    [ObservableProperty] private string _plannerSafeFractionText = "70";
    /// <summary>#34: end of the imaging run -- a clock time in the frame's local time ("05:30") or a
    /// duration ("4h", "90m"). Kept for the session (it carries across frames), not saved.</summary>
    [ObservableProperty] private string _plannerRunUntilText = "";
    /// <summary>#34: extinction coefficient k (mag/airmass); blank = the default for the frame's FILTER.</summary>
    [ObservableProperty] private string _plannerExtinctionText = "";
    /// <summary>#34: one-line read-back under the two airmass fields (what was understood).</summary>
    [ObservableProperty] private string _plannerAirmassHint = "";

    /// <summary>Opens a single file fresh -- resets the aperture and sequence state, then
    /// auto-stretches. Use LoadDirectory to open a folder as a steppable sequence instead.</summary>
    public void LoadFile(string path)
    {
        StopPlayback();
        _sequenceFiles = [path];
        _currentFrameIndex = 0;
        HasSequence = false;
        FrameSliderMaximum = 0;

        if (!LoadFileData(path)) return;

        _apertureCenter = null;
        RenderHistogram();
        AutoStretch();
        ClearResults();
        SyncFrameSliderTo(0);
        UpdateFrameLabel();
    }

    /// <summary>The file extensions the viewer treats as FITS, for directory scans and drag-drop.</summary>
    private static readonly string[] FitsExtensions = [".fits", ".fit", ".fts", ".fz"];   // .fz = tile-compressed (e.g. name.fits.fz)

    private static bool IsFitsFile(string path)
        => FitsExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Opens every .fits/.fit/.fts/.fz file in a directory (sorted by name) as a steppable
    /// sequence, matching the Python app's "Open Directory (Sequence)" -- resets the aperture and
    /// auto-stretches on the first frame, same as opening a single file fresh.</summary>
    public void LoadDirectory(string directory)
    {
        List<string> files;
        try
        {
            files = System.IO.Directory.EnumerateFiles(directory)
                .Where(IsFitsFile)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogException($"Opening directory: {directory}", ex);
            InstructionText = $"Error opening directory: {ex.Message}";
            return;
        }
        if (files.Count == 0)
        {
            InstructionText = $"No FITS files found in: {directory}";
            return;
        }

        StartSequence(files);
    }

    /// <summary>
    /// Opens whatever was dropped onto the window: any mix of FITS files and folders. Folders are
    /// expanded to their FITS contents; a single resulting file opens like Open File, several open
    /// as a steppable sequence (sorted by name, de-duplicated). Non-FITS items are ignored, with a
    /// clear message if nothing usable was dropped.
    /// </summary>
    public void LoadDropped(IReadOnlyList<string> paths)
    {
        var files = new List<string>();
        try
        {
            foreach (var p in paths)
            {
                if (System.IO.Directory.Exists(p))
                    files.AddRange(System.IO.Directory.EnumerateFiles(p).Where(IsFitsFile));
                else if (System.IO.File.Exists(p) && IsFitsFile(p))
                    files.Add(p);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogException("Opening dropped items", ex);
            InstructionText = $"Error opening dropped items: {ex.Message}";
            return;
        }

        files = files.Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                     .ToList();

        if (files.Count == 0)
        {
            InstructionText = "Nothing to open -- drop FITS files (.fits/.fit/.fts/.fz) or a folder containing them.";
            return;
        }
        if (files.Count == 1) { LoadFile(files[0]); return; }
        StartSequence(files);
    }

    /// <summary>Shared tail for opening a non-empty, already-filtered/sorted list of FITS files as a
    /// sequence: resets aperture + stretch on the first frame. Used by LoadDirectory and LoadDropped
    /// so both behave identically once the file list is known.</summary>
    private void StartSequence(List<string> files)
    {
        DiagnosticsLog.Log($"[File] Opened a {files.Count}-frame sequence.");
        StopPlayback();
        _sequenceFiles = files;
        _currentFrameIndex = 0;
        HasSequence = files.Count > 1;
        FrameSliderMaximum = Math.Max(0, files.Count - 1);

        if (!LoadFileData(files[0])) return;

        _apertureCenter = null;
        RenderHistogram();
        AutoStretch();
        ClearResults();
        SyncFrameSliderTo(0);
        UpdateFrameLabel();
    }

    /// <summary>Steps to another frame within the current sequence, keeping the aperture and the
    /// current black/white stretch fractions -- so an already-placed aperture keeps re-measuring
    /// automatically as you step through frames from the same field of view, matching the Python
    /// app's design (see its _apply_loaded_fits comment on this exact point).</summary>
    private void GoToFrame(int index)
    {
        if (index < 0 || index >= _sequenceFiles.Count) return;
        _currentFrameIndex = index;
        if (!LoadFileData(_sequenceFiles[index])) return;

        RenderHistogram();
        RenderImage();
        if (_apertureCenter is not null) { Recompute(); LogMeasurement($"frame {index + 1}/{_sequenceFiles.Count}"); }
        SyncFrameSliderTo(index);
        UpdateFrameLabel();
    }

    /// <summary>Reads pixel/header data and resolves gain/ADU-scale for one file, with no side
    /// effects on aperture, stretch, or sequence state -- the piece LoadFile/LoadDirectory/
    /// GoToFrame all share. Returns false (and leaves prior state untouched) on failure.</summary>
    private bool LoadFileData(string path)
    {
        FitsImage.Loaded loaded;
        try
        {
            loaded = FitsImage.Load(path);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.LogException($"Loading FITS file: {path}", ex);
            InstructionText = $"Error loading {System.IO.Path.GetFileName(path)}: {ex.Message}";
            return false;
        }
        if (loaded.Width == 0 || loaded.Height == 0)
        {
            InstructionText = $"No image data in: {path}";
            return false;
        }

        _pixels = loaded.Pixels;
        _width = loaded.Width;
        _height = loaded.Height;
        _header = FitsHeader.Read(path);
        _currentFilePath = path;

        var finite = Array.FindAll(_pixels, float.IsFinite);
        if (finite.Length == 0) finite = _pixels;
        _dataMin = finite.Length > 0 ? finite.Min() : 0.0;
        _dataMax = finite.Length > 0 ? finite.Max() : 1.0;
        ComputeStretchRange(finite);

        ResolveCameraForCurrentFrame();   // #32: locked profile, or header + pixels
        ColorFilterText = CameraProfileResolver.DescribeColorFilter(_header);
        ExposureText = ExposureMeter.GetExptime(_header) is double expSec ? $"{expSec:0.###} s" : "—";

        _wcs = WcsSolution.TryParse(_header);
        WcsStatusText = _wcs is null
            ? "not plate solved"
            : $"TAN{(_wcs.HasSip ? " + SIP" : "")}, {_wcs.PixelScaleArcsec:F3}\"/px";
        // A previous image's "Solved (RMS ...)" / error line must not linger against a newly loaded
        // frame. (#16 cleared it on a new *solve*; this clears it on a new *image*.) The WCS line
        // above already reflects whether THIS frame carries a solution.
        SetSolveStatus("—", StatusNeutral);
        CursorText = "";
        SeedTargetNameFromHeader();
        SyncProfileTextFromResolved();

        FileNameText = System.IO.Path.GetFileName(path);
        DiagnosticsLog.Log($"[File] Loaded {FileNameText} ({_width}x{_height}); WCS: {WcsStatusText}; "
                         + $"gain {GainText} ({GainSourceText}), ADU scale {AduScaleText}, "
                         + $"full well {FullWellText} ({FullWellSourceText}).");
        if (_header.IsFromCompressedContainer)
            DiagnosticsLog.Log($"[File] Tile-compressed: {CompressedImage.Describe(_header.Get("ZCMPTYPE").Trim().ToUpperInvariant())}"
                             + (_header.Has("ZQUANTIZ") ? $", {_header.Get("ZQUANTIZ").Trim()}" : "") + ".");
        return true;
    }

    private void SyncFrameSliderTo(int index)
    {
        _suppressFrameSliderSync = true;
        FrameSliderValue = index;
        _suppressFrameSliderSync = false;
    }

    private void UpdateFrameLabel()
        => FrameLabelText = _sequenceFiles.Count == 0 ? "Frame: -/-" : $"Frame: {_currentFrameIndex + 1}/{_sequenceFiles.Count}";

    partial void OnFrameSliderValueChanged(int value)
    {
        if (_suppressFrameSliderSync) return;
        if (value < 0 || value >= _sequenceFiles.Count) return;
        StopPlayback();
        FrameLabelText = $"Frame: {value + 1}/{_sequenceFiles.Count}";

        // Debounce: only actually load the frame after dragging pauses for 150ms, matching the
        // Python app's slider -- otherwise every tick of a fast drag triggers a full file load.
        _frameSliderDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _frameSliderDebounceCts = cts;
        _ = DebouncedSeekAsync(value, cts.Token);
    }

    private async Task DebouncedSeekAsync(int index, CancellationToken token)
    {
        try { await Task.Delay(150, token); }
        catch (OperationCanceledException) { return; }
        if (!token.IsCancellationRequested) GoToFrame(index);
    }

    [RelayCommand] private void FrameFirst() { StopPlayback(); GoToFrame(0); }
    [RelayCommand] private void FrameLast() { StopPlayback(); GoToFrame(_sequenceFiles.Count - 1); }
    [RelayCommand] private void FramePrev() { StopPlayback(); GoToFrame(_currentFrameIndex - 1); }
    [RelayCommand] private void FrameNext() { StopPlayback(); GoToFrame(_currentFrameIndex + 1); }

    /// <summary>Play/pause a 1fps loop through the sequence, wrapping around at the end --
    /// matches the Python app's fixed playback rate and wrap-around behavior.</summary>
    [RelayCommand]
    private void TogglePlay()
    {
        if (IsPlaying) { StopPlayback(); return; }
        if (_sequenceFiles.Count < 2) return;

        IsPlaying = true;
        PlayButtonGlyph = "⏸";
        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _playTimer.Tick += (_, _) => GoToFrame((_currentFrameIndex + 1) % _sequenceFiles.Count);
        _playTimer.Start();
    }

    private void StopPlayback()
    {
        _playTimer?.Stop();
        _playTimer = null;
        IsPlaying = false;
        PlayButtonGlyph = "▶";
    }

    /// <summary>v2.0.1: computes the robust display range the Black/White levels map onto, plus
    /// the ZScale limits Auto Stretch uses. Both come from one sorted subsample (~200k pixels,
    /// uniformly strided) rather than the full array -- percentiles from that many samples are
    /// far more precision than a display stretch needs, and it avoids sorting ~26M floats on
    /// every file load (the old AutoStretch sorted the whole array on every single click).
    ///
    /// The range is the 0.1/99.9 percentile window padded 25% on each side and clamped to the
    /// real data extent. The padding matters: without it the white point could never be pushed
    /// above the 99.9th percentile, so saturated star cores could not be isolated at all.</summary>
    private void ComputeStretchRange(float[] finite)
    {
        var samples = Subsample(finite, 200_000);
        if (samples.Length == 0)
        {
            _stretchMin = _dataMin; _stretchMax = _dataMax;
            _zScaleLo = _dataMin; _zScaleHi = _dataMax;
            return;
        }
        Array.Sort(samples);

        double lo = Percentile(samples, 0.001);
        double hi = Percentile(samples, 0.999);
        if (hi <= lo) { lo = _dataMin; hi = _dataMax; }

        double pad = 0.25 * (hi - lo);
        _stretchMin = Math.Max(_dataMin, lo - pad);
        _stretchMax = Math.Min(_dataMax, hi + pad);
        if (_stretchMax <= _stretchMin) { _stretchMin = _dataMin; _stretchMax = _dataMax; }

        // ZScale gets its own ~1000-pixel sample taken from the image in SPATIAL order and then
        // sorted -- exactly how astropy samples -- rather than being handed the big subsample
        // above. Both details matter and were confirmed empirically, not assumed:
        //   * the algorithm is genuinely sample-size sensitive (its slope fit is per-sample-
        //     index), so feeding it 200k points instead of 1000 shifts the result materially
        //     (astropy itself returns 528.0/902.6 at its default nsamples=1000 but 465.0/865.7
        //     at 200704 on the same frame);
        //   * decimating an already-sorted array is not the same sample as sorting a spatial
        //     stride, and produced a different answer in testing.
        var zSamples = Subsample(finite, 1000);
        Array.Sort(zSamples);
        (_zScaleLo, _zScaleHi) = ZScale(zSamples);
    }

    private static float[] Subsample(float[] src, int target)
    {
        if (src.Length <= target) return (float[])src.Clone();
        int stride = src.Length / target;
        var outp = new float[src.Length / stride];
        for (int i = 0; i < outp.Length; i++) outp[i] = src[i * stride];
        return outp;
    }

    /// <summary>Percentile of an already-sorted array. q is a fraction (0.999 = 99.9th).</summary>
    private static double Percentile(float[] sorted, double q)
    {
        if (sorted.Length == 0) return 0.0;
        int i = (int)(q * (sorted.Length - 1));
        return sorted[Math.Clamp(i, 0, sorted.Length - 1)];
    }

    /// <summary>IRAF/DS9 ZScale on an already-sorted sample -- the algorithm astropy's
    /// ZScaleInterval implements, and what the Python viewer used as its default stretch
    /// (the C# port shipped a 1/99-percentile stand-in instead, noted in the original
    /// RenderImage comment as deferred to a follow-up pass; this is that pass).
    ///
    /// Fits a line to the sorted sample with iterative sigma-clipped rejection, then divides
    /// the slope by the contrast factor to open the window around the median. Verified against
    /// astropy on a real light frame -- see the version notes.</summary>
    private static (double lo, double hi) ZScale(
        float[] sorted, double contrast = 0.25, double krej = 2.5, int maxIterations = 5)
    {
        int npix = sorted.Length;
        if (npix < 5) return (sorted[0], sorted[^1]);

        double zmin = sorted[0], zmax = sorted[^1];
        int centerPixel = (npix - 1) / 2;
        double median = (npix % 2 == 1)
            ? sorted[centerPixel]
            : 0.5 * (sorted[npix / 2 - 1] + sorted[npix / 2]);

        int minpix = Math.Max(5, (int)(npix * 0.5));
        int ngrow = Math.Max(1, (int)(npix * 0.01));
        var bad = new bool[npix];
        int ngood = npix, lastNgood = npix + 1;
        double slope = 0.0, intercept = 0.0;

        for (int it = 0; it < maxIterations; it++)
        {
            if (ngood >= lastNgood || ngood < minpix) break;

            // Least-squares line fit over surviving points (x = index). numpy's polyfit with
            // 0/1 weights is equivalent to simply excluding the zero-weight points.
            double sx = 0, sy = 0, sxx = 0, sxy = 0; int n = 0;
            for (int i = 0; i < npix; i++)
            {
                if (bad[i]) continue;
                sx += i; sy += sorted[i]; sxx += (double)i * i; sxy += (double)i * sorted[i]; n++;
            }
            if (n < 2) break;
            double denom = n * sxx - sx * sx;
            if (Math.Abs(denom) < 1e-12) break;
            slope = (n * sxy - sx * sy) / denom;
            intercept = (sy - slope * sx) / n;

            // Population sigma (ddof=0, matching numpy's default) of the surviving residuals.
            double ss = 0;
            for (int i = 0; i < npix; i++)
            {
                if (bad[i]) continue;
                double r = sorted[i] - (i * slope + intercept);
                ss += r * r;
            }
            double sigma = Math.Sqrt(ss / n);
            if (sigma <= 0) break;

            // Rejection is CUMULATIVE -- a point once rejected is never reinstated. Resetting
            // the mask each pass instead (the obvious-looking alternative) gives a visibly
            // different answer; this mirrors astropy.
            double thresh = krej * sigma;
            for (int i = 0; i < npix; i++)
            {
                double r = sorted[i] - (i * slope + intercept);
                if (Math.Abs(r) > thresh) bad[i] = true;
            }

            // Grow the reject mask, equivalent to astropy's
            // np.convolve(badpix, np.ones(ngrow), mode="same"): for a kernel of length M the
            // "same" window around i spans [i - (M-1-half), i + half] with half = (M-1)/2.
            int half = (ngrow - 1) / 2;
            int lowSpan = ngrow - 1 - half;
            var grown = new bool[npix];
            for (int i = 0; i < npix; i++)
            {
                int from = Math.Max(0, i - lowSpan);
                int to = Math.Min(npix - 1, i + half);
                for (int k = from; k <= to; k++)
                {
                    if (bad[k]) { grown[i] = true; break; }
                }
            }
            bad = grown;

            lastNgood = ngood;
            ngood = 0;
            for (int i = 0; i < npix; i++) if (!bad[i]) ngood++;
        }

        if (ngood >= minpix)
        {
            double s = contrast > 0 ? slope / contrast : slope;
            zmin = Math.Max(zmin, median - (centerPixel - 1) * s);
            zmax = Math.Min(zmax, median + (npix - centerPixel) * s);
        }
        if (zmax <= zmin) { zmin = sorted[0]; zmax = sorted[^1]; }
        return (zmin, zmax);
    }

    /// <summary>ZScale stretch -- matches the Python app's default (and its Auto Stretch button).
    /// Limits are precomputed at load, so this is now instant instead of re-sorting every click.</summary>
    [RelayCommand]
    private void AutoStretch()
    {
        if (_pixels.Length == 0) return;
        double range = Math.Max(_stretchMax - _stretchMin, 1e-10);

        _suppressStretchRender = true;
        BlackLevel = Math.Clamp((_zScaleLo - _stretchMin) / range, 0.0, 1.0);
        _suppressStretchRender = false;
        WhiteLevel = Math.Clamp((_zScaleHi - _stretchMin) / range, 0.0, 1.0);
        RenderImage();
        DiagnosticsLog.Log($"[UI] Auto Stretch (ZScale) -> black {BlackLevel:F3}, white {WhiteLevel:F3}.");
    }

    /// <summary>Called by the view when the user clicks on the displayed image, in native
    /// image-pixel coordinates (0,0 = top-left).</summary>
    public void OnImageClicked(double px, double py)
    {
        bool found = PlaceApertureAt(px, py);
        LogMeasurement(found ? "click (centroided)" : "click (no star, recentred)");
    }

    /// <summary>Logs the current aperture + its measurement to the diagnostics log. Called on
    /// discrete actions (a click, a drag release, a frame step) rather than on every drag tick, so
    /// the log stays a readable activity trail instead of flooding.</summary>
    public void LogMeasurement(string trigger)
    {
        if (_apertureCenter is not { } c) return;
        string radec = _wcs is null ? "" : $" [{ApertureRaDecText}]";
        DiagnosticsLog.Log($"[Photometry] {trigger}: centre ({c.X:F1}, {c.Y:F1}){radec} "
                         + $"r={_apertureRadius:F1} ap-px={ApertureCountText} sky={SkyMedianText} "
                         + $"peak={PeakText} e-={TotalElectronsText} precision={PrecisionText} meter={MeterStateText}");
    }

    /// <summary>
    /// Centroids near (px, py), places and auto-sizes the aperture set there, and re-measures.
    /// Returns true if a star was actually found -- false means the centroid failed and the
    /// aperture was simply recentred on the given point with its existing geometry (matching the
    /// Python app's behavior). Shared by manual clicks and by Find Target, so a name-resolved
    /// placement goes through the exact same path as a click and can't drift from it.
    /// </summary>
    /// <param name="peakSearchRadius">How far from (px, py) to hunt for the star, in pixels. Null
    /// keeps StarCentroid's click-tuned default; Find Target passes a wider value because a
    /// catalogue position has a larger error budget than a mouse click.</param>
    private bool PlaceApertureAt(double px, double py, int? peakSearchRadius = null)
    {
        if (_pixels.Length == 0) return false;

        var found = peakSearchRadius is { } searchPx
            ? StarCentroid.TryCentroid(_pixels, _width, _height, px, py, _profile.EffectiveGainEPerStoredUnit, searchPx)
            : StarCentroid.TryCentroid(_pixels, _width, _height, px, py, _profile.EffectiveGainEPerStoredUnit);
        if (found is { } r)
        {
            _apertureCenter = (r.CenterX, r.CenterY);
            _apertureRadius = r.Radius;
            _annulusInner = r.AnnulusInner;
            _annulusOuter = r.AnnulusOuter;
        }
        else
        {
            _apertureCenter = (px, py);
        }

        SyncGeometryTextFromCurrent();
        UpdateApertureOverlay();
        Recompute();
        return found is not null;
    }

    /// <summary>Current aperture center, for the view's click-vs-drag gesture handling on the
    /// image (it needs a starting point to compute a drag delta from).</summary>
    public (double X, double Y)? GetApertureCenter() => _apertureCenter;

    /// <summary>The currently loaded file's header and path, for the FITS Header viewer/editor
    /// window -- null path means no file is loaded (the header is an empty placeholder then).</summary>
    public FitsHeader CurrentHeader => _header;
    public string? CurrentFilePath => _currentFilePath;

    /// <summary>Repositions the existing aperture/annulus set to a new center, keeping all three
    /// radii unchanged -- called by the view while the user drags an already-placed aperture,
    /// as opposed to a plain click which re-centroids and re-sizes.</summary>
    public void MoveApertureTo(double newCenterX, double newCenterY)
    {
        if (_apertureCenter is null) return;
        _apertureCenter = (newCenterX, newCenterY);
        UpdateApertureOverlay();
        Recompute();
    }

    private void UpdateApertureOverlay()
    {
        if (_apertureCenter is not { } c)
        {
            ApertureVisible = false;
            return;
        }
        ApertureVisible = true;
        (ApertureLeft, ApertureTop, ApertureSize) = CircleBounds(c.X, c.Y, _apertureRadius);
        (AnnulusInnerLeft, AnnulusInnerTop, AnnulusInnerSize) = CircleBounds(c.X, c.Y, _annulusInner);
        (AnnulusOuterLeft, AnnulusOuterTop, AnnulusOuterSize) = CircleBounds(c.X, c.Y, _annulusOuter);
    }

    private static (double Left, double Top, double Size) CircleBounds(double cx, double cy, double radius)
        => (cx - radius, cy - radius, radius * 2.0);

    /// <summary>Fit-to-window scale for the current image given the available viewport size, or
    /// 1.0 if there's no image loaded yet. Called from the view's code-behind, which is the one
    /// side that knows the actual viewport dimensions.</summary>
    public double ComputeFitScale(double viewportWidth, double viewportHeight)
    {
        if (_width == 0 || _height == 0 || viewportWidth <= 0 || viewportHeight <= 0) return 1.0;
        return Math.Min(viewportWidth / _width, viewportHeight / _height);
    }

    [RelayCommand]
    private void ZoomIn() { ZoomScale = Math.Min(ZoomScale * 1.25, 20.0); DiagnosticsLog.Log($"[UI] Zoom In -> {ZoomScale:P0}."); }

    [RelayCommand]
    private void ZoomOut() { ZoomScale = Math.Max(ZoomScale * 0.8, 0.02); DiagnosticsLog.Log($"[UI] Zoom Out -> {ZoomScale:P0}."); }

    [RelayCommand]
    private void ZoomOneToOne() { ZoomScale = 1.0; DiagnosticsLog.Log("[UI] Zoom 1:1."); }

    // Fine-adjustment step for the black/white level +/- buttons -- finer than a typical
    // slider-drag increment (1% of the robust [_stretchMin, _stretchMax] range per click).
    private const double LevelStep = 0.01;

    [RelayCommand]
    private void BlackDown() => BlackLevel = Math.Clamp(BlackLevel - LevelStep, 0.0, WhiteLevel);

    [RelayCommand]
    private void BlackUp() => BlackLevel = Math.Clamp(BlackLevel + LevelStep, 0.0, WhiteLevel);

    [RelayCommand]
    private void WhiteDown() => WhiteLevel = Math.Clamp(WhiteLevel - LevelStep, BlackLevel, 1.0);

    [RelayCommand]
    private void WhiteUp() => WhiteLevel = Math.Clamp(WhiteLevel + LevelStep, BlackLevel, 1.0);

    /// <summary>
    /// Pushes the resolved/loaded CameraProfile values into their Text properties. Guarded by
    /// _suppressProfileSync: without it, setting GainText here (first) fires
    /// OnGainTextChanged -> ApplyProfileFieldsFromText, which re-reads AduScaleText/FullWellText
    /// at their *pre-sync* values (still "" at startup, or whatever was displayed for the
    /// previous file) and immediately saves -- wiping out the very AduScale/FullWellElectrons
    /// values this method is about to display, before their own lines below ever run. Confirmed
    /// as the actual cause of ADU scale/Full well silently failing to persist: it fires any time
    /// GainText's displayed value actually changes, which is most file opens across a session.
    /// </summary>
    private void SyncProfileTextFromResolved()
    {
        _suppressProfileSync = true;
        GainText = _profile.GainEPerAdu?.ToString("G6") ?? GainText;
        AduScaleText = _profile.AduScale?.ToString("G6") ?? "";
        FullWellText = _profile.FullWellElectrons?.ToString("G6") ?? "";   // clear when null, don't keep a stale value
        ReadNoiseText = _profile.ReadNoiseElectrons?.ToString("G4") ?? "";
        TargetElectronsText = _profile.TargetElectrons.ToString("G6");
        GainSourceText = string.IsNullOrEmpty(_profile.GainSource) ? "manual entry" : _profile.GainSource;
        AduScaleSourceText = string.IsNullOrEmpty(_profile.AduScaleSource) ? "manual entry" : _profile.AduScaleSource;
        FullWellSourceText = string.IsNullOrEmpty(_profile.FullWellSource) ? "manual entry" : _profile.FullWellSource;
        UpdateEffectiveGainText();
        PlannerMarginText = _profile.PlannerMargin.ToString("0.0#");
        PlannerBestSeeingText = _profile.PlannerBestSeeingArcsec.ToString("0.0#");
        PlannerSafeFractionText = (_profile.PlannerSafeFraction * 100).ToString("0");
        PlannerMarginMode = _profile.PlannerMode == PlannerMode.Margin;
        PlannerBestSeeingMode = _profile.PlannerMode == PlannerMode.BestSeeing;
        _suppressProfileSync = false;
    }

    partial void OnBlackLevelChanged(double value) { if (!_suppressStretchRender) RenderImage(); }
    partial void OnWhiteLevelChanged(double value) { if (!_suppressStretchRender) RenderImage(); }

    partial void OnGainTextChanged(string value) { UpdateCameraAttention(); if (_suppressProfileSync) return; ApplyProfileFieldsFromText(); Recompute(); }
    partial void OnAduScaleTextChanged(string value) { if (_suppressProfileSync) return; ApplyProfileFieldsFromText(); Recompute(); }
    partial void OnReadNoiseTextChanged(string value)
    {
        if (_suppressProfileSync) return;
        ApplyProfileFieldsFromText();
        // Read noise only feeds the sky-noise ADU-scale estimate, so redo that for the frame on
        // screen when it is the one in use (or was inconclusive), and leave other values alone.
        if (_pixels.Length > 0 && !ProfileLocked
            && (_profile.AduScaleSource.StartsWith("estimated from sky noise") || _profile.AduScaleSource.StartsWith("unverified")))
        {
            var note = CameraProfileResolver.ResolveAduScale(_profile, _header, _pixels, _width, _height);
            if (note is not null) DiagnosticsLog.Log($"[ADU scale] {note}");
            CameraProfileResolver.ResolveFullWell(_profile, _header);
            SyncProfileTextFromResolved();
            SaveProfile();
        }
        Recompute();
    }
    partial void OnFullWellTextChanged(string value)
    {
        if (_suppressProfileSync) return;

        // Clearing the field means "reset to auto-derived": re-derive for the current frame right
        // now instead of leaving a blank manual value stuck until the next file load. Without this
        // there was no way to un-set a manual full well from the UI (clearing it just left it blank).
        if (string.IsNullOrWhiteSpace(value))
        {
            _profile.FullWellElectrons = null;
            _profile.FullWellSource = "";
            if (_pixels.Length > 0)
                CameraProfileResolver.ResolveFullWell(_profile, _header);   // needs gain + BITPIX
            SyncProfileTextFromResolved();   // fills the field with the derived value + its source
            SaveProfile();
            Recompute();
            return;
        }

        // Typing a value makes it the user's number -- label it honestly, and stop claiming it came
        // from the header. The next file load re-derives and may supersede it (see
        // CameraProfileResolver.ResolveFullWell for when it defers to a manual value).
        _profile.FullWellSource = "manual entry";
        ApplyProfileFieldsFromText();   // parses the text into _profile.FullWellElectrons

        // Issue #10: a hand-typed value above the ADC-limited ceiling is physically unreachable at
        // this gain/ADU scale -- keeping it would understate saturation (the meter would divide the
        // peak by a well that never fills). Cap it to the ceiling and say so. Values BELOW the
        // ceiling are legitimate (the pixel fills first) and are left exactly as entered.
        if (CameraProfileResolver.AdcLimitedFullWell(_profile, _header) is double cap
            && _profile.FullWellElectrons is double fw && fw > cap)
        {
            _profile.FullWellElectrons = cap;
            _profile.FullWellSource = "manual (capped at ADC ceiling)";
            _suppressProfileSync = true;
            FullWellText = cap.ToString("0.#");
            _suppressProfileSync = false;
            FullWellSourceText = _profile.FullWellSource;
            InstructionText = $"Full well capped to the ADC ceiling (~{cap:F0} e-): a larger value "
                            + "is unreachable at this gain and ADU scale, so it would understate "
                            + "saturation. Clear the field to auto-derive.";
            SaveProfile();
        }
        else
        {
            FullWellSourceText = "manual entry";
        }
        Recompute();
    }
    partial void OnTargetElectronsTextChanged(string value) { if (_suppressProfileSync) return; ApplyProfileFieldsFromText(); Recompute(); }

    // ── Exposure planner settings ────────────────────────────────────────────────────────────────
    partial void OnPlannerMarginModeChanged(bool value)
    {
        if (_suppressProfileSync || !value) return;
        PlannerBestSeeingMode = false;
        _profile.PlannerMode = PlannerMode.Margin;
        SaveProfile(); Recompute();
    }
    partial void OnPlannerBestSeeingModeChanged(bool value)
    {
        if (_suppressProfileSync || !value) return;
        PlannerMarginMode = false;
        _profile.PlannerMode = PlannerMode.BestSeeing;
        SaveProfile(); Recompute();
    }
    partial void OnPlannerMarginTextChanged(string value) { if (_suppressProfileSync) return; ApplyPlannerFieldsFromText(); Recompute(); }
    partial void OnPlannerBestSeeingTextChanged(string value) { if (_suppressProfileSync) return; ApplyPlannerFieldsFromText(); Recompute(); }
    partial void OnPlannerSafeFractionTextChanged(string value) { if (_suppressProfileSync) return; ApplyPlannerFieldsFromText(); Recompute(); }
    partial void OnPlannerRunUntilTextChanged(string value) => Recompute();
    partial void OnPlannerExtinctionTextChanged(string value) => Recompute();

    /// <summary>#34: the target's airmass over the planned run, from the header's time and site and
    /// the target position (aperture centre via the WCS, else the header's RA/DEC). Null with a
    /// reason when something is missing.</summary>
    private (AirmassRun? Run, string? Note, TimeSpan? LocalOffset) BuildAirmassRun()
    {
        var (kDefault, band) = AirmassModel.DefaultExtinction(_header.Get("FILTER"));
        bool kTyped = NumericParse.TryParse(PlannerExtinctionText, out var kUser) && kUser >= 0 && kUser < 2;
        double k = kTyped ? kUser : kDefault;
        string kSource = kTyped ? "your value" : $"default for {band}";

        if (string.IsNullOrWhiteSpace(PlannerRunUntilText))
        {
            PlannerAirmassHint = $"Enter when imaging ends to include the airmass change. k default {kDefault:0.00} ({band}).";
            return (null, "no end time entered", null);
        }
        if (AirmassModel.FrameMidUtc(_header) is not DateTime frameUtc)
        {
            PlannerAirmassHint = "The header has no DATE-OBS, so the run can't be placed in time.";
            return (null, "no DATE-OBS", null);
        }
        TimeSpan? hdrOffset = AirmassModel.HeaderLocalOffset(_header);
        TimeSpan offset = hdrOffset ?? TimeZoneInfo.Local.GetUtcOffset(frameUtc);
        if (AirmassModel.ParseRunEnd(PlannerRunUntilText, frameUtc, offset) is not DateTime endUtc)
        {
            PlannerAirmassHint = "Couldn't read that -- use a clock time like 05:30 or a duration like 4h or 90m.";
            return (null, "end time not understood", offset);
        }
        if (_header.GetDouble("SITELAT") is not double lat || _header.GetDouble("SITELONG") is not double lon)
        {
            PlannerAirmassHint = "The header has no SITELAT/SITELONG, so the target's altitude can't be worked out.";
            return (null, "no site position in the header", offset);
        }
        double ra, dec;
        if (_wcs is not null && _apertureCenter is not null)
            (ra, dec) = _wcs.PixelToWorld(_apertureCenter.Value.X, _apertureCenter.Value.Y);
        else if (_header.GetDouble("RA") is double hra && _header.GetDouble("DEC") is double hdec)
            (ra, dec) = (hra, hdec);
        else
        {
            PlannerAirmassHint = "No target position: plate-solve the frame, or it needs RA/DEC in the header.";
            return (null, "no target position", offset);
        }
        var run = AirmassModel.Run(ra, dec, lat, lon, frameUtc, endUtc, k, kSource);
        string zone = hdrOffset is not null ? "frame's local time" : "this PC's time zone";
        string endLocal = (endUtc + offset).ToString("HH:mm");
        if (run is null)
        {
            PlannerAirmassHint = "The target is below the horizon at this frame's time.";
            return (null, "target below the horizon", offset);
        }
        PlannerAirmassHint = $"Run {(endUtc - frameUtc).TotalHours:0.0} h, ends {endLocal} ({zone}); "
                           + $"k = {k:0.00} ({kSource}).";
        if (_header.GetDouble("AIRMASS") is double hx && Math.Abs(hx - run.X0) > 0.05)
            DiagnosticsLog.Log($"[Planner] Computed airmass {run.X0:0.000} differs from the header's AIRMASS {hx:0.000}.");
        return (run, null, offset);
    }

    private void ApplyPlannerFieldsFromText()
    {
        if (NumericParse.TryParse(PlannerMarginText, out var mg) && mg >= 1.0) _profile.PlannerMargin = mg;
        if (NumericParse.TryParse(PlannerBestSeeingText, out var bs) && bs > 0) _profile.PlannerBestSeeingArcsec = bs;
        if (NumericParse.TryParse(PlannerSafeFractionText, out var sf) && sf > 0)
            _profile.PlannerSafeFraction = sf > 1.5 ? sf / 100.0 : sf;   // accept "70" or "0.70"
        SaveProfile();
    }

    private void ApplyProfileFieldsFromText()
    {
        _profile.GainEPerAdu = NumericParse.TryParse(GainText, out var g) ? g : null;
        _profile.AduScale = NumericParse.TryParse(AduScaleText, out var a) ? a : null;
        _profile.ReadNoiseElectrons = NumericParse.TryParse(ReadNoiseText, out var rn) && rn > 0 ? rn : null;
        _profile.FullWellElectrons = NumericParse.TryParse(FullWellText, out var fw) ? fw : null;
        _profile.TargetElectrons = NumericParse.TryParse(TargetElectronsText, out var t) ? t : 100_000;
        UpdateEffectiveGainText();
        SaveProfile();
    }

    private void UpdateEffectiveGainText()
    {
        if (_profile.EffectiveGainEPerStoredUnit is not double eff) { EffectiveGainText = "— (enter a gain)"; return; }
        double scale = _profile.AduScale is > 0 ? _profile.AduScale.Value : 1.0;
        EffectiveGainText = scale == 1.0
            ? $"{eff:G4} e- per stored unit"
            : $"{eff:G4} e- per stored unit ({_profile.GainEPerAdu!.Value:G6} / {scale:G6})";
    }

    partial void OnApertureRadiusValueChanged(decimal? value) { if (_suppressGeometrySync) return; ApplyGeometryFieldsFromValues(); }
    partial void OnAnnulusInnerValueChanged(decimal? value) { if (_suppressGeometrySync) return; ApplyGeometryFieldsFromValues(); }
    partial void OnAnnulusOuterValueChanged(decimal? value) { if (_suppressGeometrySync) return; ApplyGeometryFieldsFromValues(); }

    private void ApplyGeometryFieldsFromValues()
    {
        if (ApertureRadiusValue is { } r && r > 0) _apertureRadius = (double)r;
        if (AnnulusInnerValue is { } ri && ri > 0) _annulusInner = (double)ri;
        if (AnnulusOuterValue is { } ro && ro > 0) _annulusOuter = (double)ro;
        UpdateApertureOverlay();
        Recompute();
    }

    /// <summary>Pushes the current radii into their bound Value properties, guarded the same way
    /// as SyncProfileTextFromResolved -- otherwise setting ApertureRadiusValue here would fire
    /// OnApertureRadiusValueChanged -> ApplyGeometryFieldsFromValues, which re-reads
    /// AnnulusInnerValue/AnnulusOuterValue at their stale pre-sync values.</summary>
    private void SyncGeometryTextFromCurrent()
    {
        _suppressGeometrySync = true;
        ApertureRadiusValue = (decimal)_apertureRadius;
        AnnulusInnerValue = (decimal)_annulusInner;
        AnnulusOuterValue = (decimal)_annulusOuter;
        _suppressGeometrySync = false;
    }

    private void Recompute()
    {
        if (_apertureCenter is not { } c || _pixels.Length == 0)
        {
            ClearResults();
            return;
        }

        var aperture = new ApertureGeometry(c.X, c.Y, _apertureRadius, _annulusInner, _annulusOuter);
        var result = PhotometryEngine.Analyze(_pixels, _width, _height, _header, aperture, _profile);
        if (result is null)
        {
            ClearResults();
            return;
        }

        CenterText = $"{c.X:F1}, {c.Y:F1}";
        UpdateApertureRaDec();
        ApertureCountText = result.Aperture.NAperturePixels.ToString("F1");
        SkyMedianText = result.Aperture.SkyMedian.ToString("F3");
        SkySigmaText = result.Aperture.SkySigma.ToString("F3");
        PeakText = result.Aperture.Peak.ToString("F2");
        TotalElectronsText = result.Electrons is double e ? e.ToString("F1") : "— (set gain)";
        PrecisionText = result is { PrecisionMmag: double mmag, PrecisionPpt: double ppt, Snr: double snr }
            ? $"{mmag:F1} mmag  ·  {ppt:F2} ppt  (SNR {snr:F0})"
            : "— (set gain)";

        var m = result.Meter;
        MeterStateText = string.IsNullOrEmpty(m.Detail) ? StateLabel(m.State) : $"{StateLabel(m.State)}  ({m.Detail})";
        MeterRecommendationText = m.Recommendation;
        MeterColor = new SolidColorBrush(StateColor(m.State));

        // Bar colours reflect exposure QUALITY, not just the raw fill level, so a TOO FAINT frame
        // doesn't show a reassuring green saturation bar (its peak is low, but that's underexposure,
        // not a well-tuned frame). Both bars key off the meter's overall verdict.
        //   Saturation: red saturating (>=85) / amber approaching (70-85) / blue underexposed (too
        //   faint -- headroom, but not by design) / green healthy.
        //   Signal: red too faint / amber low (<0.7x) / blue excess (>3x) / green good.
        var state = m.State;

        if (m.SaturationPercent is double sat)
        {
            SatBarValue = Math.Clamp(sat, 0, 100);
            SatBarBrush =
                sat >= ExposureMeter.SaturationWarnPct ? BarRed :
                sat >= 70 ? BarAmber :
                state == ExposureMeterState.TooFaint ? BarBlue :
                BarGreen;
            SatBarLabel = $"{sat:F0}% {m.SaturationBasis}";
        }
        else { SatBarValue = 0; SatBarBrush = StatusNeutral; SatBarLabel = "— (set gain)"; }

        // Signal bar: total electrons vs target, as a % of target (clamped to 100 = target reached).
        if (result.Electrons is double el && _profile.TargetElectrons > 0)
        {
            double pct = el / _profile.TargetElectrons * 100.0;
            SignalBarValue = Math.Clamp(pct, 0, 100);
            SignalBarBrush =
                state is ExposureMeterState.TooFaint or ExposureMeterState.Saturated ? BarRed :
                el > ExposureMeter.TargetHighMult * _profile.TargetElectrons ? BarBlue :
                pct < ExposureMeter.TargetLowFrac * 100.0 ? BarAmber :
                BarGreen;
            // Aperture SNR (sky + read + dark noise included via the measured background) beside the
            // multiple -- lower than sqrt(electrons), and the gap shows what the background costs.
            SignalBarLabel = result.Snr is double snrVal
                ? $"{el / _profile.TargetElectrons:F2}x target · SNR {snrVal:F0}"
                : $"{el / _profile.TargetElectrons:F2}x target";
        }
        else { SignalBarValue = 0; SignalBarBrush = StatusNeutral; SignalBarLabel = "— (set gain)"; }

        UpdatePlanner(result);
    }

    /// <summary>Set-and-forget exposure advice: what exposure keeps the peak under a safe fraction of
    /// full well even after the seeing tightens later in an unattended run. Keys off the measured
    /// frame + the planner settings; see ExposurePlanner.</summary>
    private void UpdatePlanner(PhotometryResult result)
    {
        // Sky in the same electron basis as the peak (electron conversion is linear, so the
        // peak/sky ADU ratio carries straight over).
        double? skyE = result.PeakElectrons is double pe && result.Aperture.Peak != 0
            ? pe * (result.Aperture.SkyMedian / result.Aperture.Peak)
            : (double?)null;

        var (run, airmassNote, localOffset) = BuildAirmassRun();
        var p = ExposurePlanner.Compute(
            result.PeakElectrons, skyE, result.Electrons, _profile.FullWellElectrons,
            ExposureMeter.GetExptime(_header),
            _profile.PlannerMode, _profile.PlannerMargin, _profile.PlannerBestSeeingArcsec,
            _wcs?.PixelScaleArcsec, _profile.PlannerSafeFraction,
            run, airmassNote, localOffset, _profile.TargetElectrons);

        PlannerHeadlineText = p.Available ? p.Headline : "Exposure planner";
        PlannerDetailText = p.Detail;
        PlannerColor = !p.Available ? StatusNeutral : p.Risk switch
        {
            PlannerRisk.High => BarRed,
            PlannerRisk.Moderate => BarAmber,
            _ => BarGreen,
        };
    }

    private static string StateLabel(ExposureMeterState s) => s switch
    {
        ExposureMeterState.TooFaint => "TOO FAINT",
        ExposureMeterState.Saturated => "SATURATED",
        ExposureMeterState.NearSaturation => "NEAR SATURATION",
        ExposureMeterState.LowSignal => "LOW SIGNAL",
        ExposureMeterState.ExcessSignal => "EXCESS SIGNAL",
        _ => "GOOD",
    };

    private static Color StateColor(ExposureMeterState s) => s switch
    {
        ExposureMeterState.TooFaint or ExposureMeterState.NearSaturation
            or ExposureMeterState.Saturated => Color.Parse("#bf616a"),
        ExposureMeterState.LowSignal => Color.Parse("#ebcb8b"),
        ExposureMeterState.ExcessSignal => Color.Parse("#88c0d0"),
        _ => Color.Parse("#a3be8c"),
    };

    private void ClearResults()
    {
        CenterText = ApertureCountText = SkyMedianText = SkySigmaText = PeakText = TotalElectronsText = "—";
        PrecisionText = "—";
        ApertureRaDecText = "—";
        MeterStateText = "—";
        MeterRecommendationText = "";
        MeterColor = TextFg;
        SatBarValue = 0; SatBarBrush = StatusNeutral; SatBarLabel = "—";
        SignalBarValue = 0; SignalBarBrush = StatusNeutral; SignalBarLabel = "—";
        PlannerHeadlineText = "Exposure planner"; PlannerDetailText = ""; PlannerColor = StatusNeutral;
        UpdateApertureOverlay();
    }

    /// <summary>Grayscale linear stretch between BlackLevel/WhiteLevel (fractions of the robust
    /// [_stretchMin, _stretchMax] range). ZScale itself now lives in AutoStretch, closing out the
    /// "deferred to a follow-up pass" note this comment used to carry; per-colormap variety from
    /// the Python app is still not ported. Runs the per-pixel loop in parallel across rows: at full
    /// camera resolution (e.g. 5496x3672) the scalar version blocked the UI thread for ~140ms on
    /// every slider drag tick and every playback frame, long enough to visibly stick hover/focus
    /// highlights on whatever button the pointer happened to be over (confirmed via timing, not
    /// just suspected -- this is the same bug behind the faded control-area rectangles).</summary>
    private void RenderImage()
    {
        if (_pixels.Length == 0) return;

        double range = Math.Max(_stretchMax - _stretchMin, 1e-10);
        double vmin = _stretchMin + BlackLevel * range;
        double vmax = _stretchMin + WhiteLevel * range;
        if (vmax <= vmin) vmax = vmin + 1e-6;
        double scale = 255.0 / (vmax - vmin);

        var bmp = new WriteableBitmap(
            new Avalonia.PixelSize(_width, _height), new Avalonia.Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);

        using var fb = bmp.Lock();
        nint baseAddress = fb.Address;
        int rowBytes = fb.RowBytes;
        int width = _width, height = _height;
        var pixels = _pixels;
        byte[] lutR = _lutR, lutG = _lutG, lutB = _lutB;   // BGRA8888: byte order in memory is B,G,R,A

        Parallel.For(0, height, y =>
        {
            unsafe
            {
                byte* row = (byte*)baseAddress + y * rowBytes;
                int rowOffset = y * width;
                for (int x = 0; x < width; x++)
                {
                    float v = pixels[rowOffset + x];
                    int g = (int)Math.Clamp((v - vmin) * scale, 0.0, 255.0);
                    int o = x * 4;
                    row[o + 0] = lutB[g]; row[o + 1] = lutG[g]; row[o + 2] = lutR[g]; row[o + 3] = 255;
                }
            }
        });

        DisplayImage = bmp;
    }

    /// <summary>Renders a 256-bin histogram of the current image's finite pixel values as a
    /// small bitmap. Bar heights use log(1+count) since astro frames are dominated by a huge
    /// sky-background spike that would otherwise swamp everything else on a linear scale.</summary>
    private void RenderHistogram()
    {
        const int bins = 256;
        const int w = 512, h = 70;

        var counts = new long[bins];
        // v2.0.1: bin over the same robust range the Black/White levels map onto, so the
        // histogram, the sliders and the red/yellow level lines all share one X axis. Binning
        // over the raw data range instead put ~99.99% of an astro frame's pixels inside the
        // leftmost bin or two, leaving the rest of the histogram a flat empty strip.
        // Out-of-range pixels pile into the end bins, which is the honest thing to show: they
        // really are clipped at the current display range.
        double range = Math.Max(_stretchMax - _stretchMin, 1e-10);
        foreach (var v in _pixels)
        {
            if (!float.IsFinite(v)) continue;
            int b = (int)((v - _stretchMin) / range * bins);
            if (b < 0) b = 0;
            if (b >= bins) b = bins - 1;
            counts[b]++;
        }

        double maxLog = 0.0;
        foreach (var c in counts) maxLog = Math.Max(maxLog, Math.Log(1 + c));
        if (maxLog <= 0) maxLog = 1.0;

        var bmp = new WriteableBitmap(
            new Avalonia.PixelSize(w, h), new Avalonia.Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);

        using var fb = bmp.Lock();
        unsafe
        {
            byte* ptr = (byte*)fb.Address;
            for (int y = 0; y < h; y++)
            {
                byte* row = ptr + y * fb.RowBytes;
                for (int x = 0; x < w; x++)
                {
                    int bin = x * bins / w;
                    double barHeight = Math.Log(1 + counts[bin]) / maxLog * h;
                    bool lit = (h - y) <= barHeight;
                    // Nord (#28): frost #88c0d0 bars on a ground a shade darker than the window (#242933).
                    byte r = lit ? (byte)0x88 : (byte)0x24;
                    byte g = lit ? (byte)0xc0 : (byte)0x29;
                    byte bl = lit ? (byte)0xd0 : (byte)0x33;
                    int o = x * 4;
                    row[o + 0] = bl; row[o + 1] = g; row[o + 2] = r; row[o + 3] = 255;
                }
            }
        }

        HistogramImage = bmp;
    }

    [RelayCommand]
    private void ClearAperture()
    {
        _apertureCenter = null;
        ClearResults();
        DiagnosticsLog.Log("[UI] Clear Aperture.");
    }
}
