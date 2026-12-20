using System;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using SimpleFitsViewer.Services;

namespace SimpleFitsViewer.Views;

/// <summary>
/// Tools > Plate Solver: choose the solver backend (StarFix or ASTAP, #19) and view/override where
/// FluxLab finds each. Paths are optional -- left blank, FluxLab auto-discovers a standard install.
/// Shows live whether the chosen backend is currently found so a bad path is caught here rather than
/// only when Plate Solve is pressed.
/// </summary>
public class PlateSolverSettingsWindow : Window
{
    private readonly SolverConfig _cfg;
    private readonly RadioButton _starfixRadio;
    private readonly RadioButton _astapRadio;
    private readonly TextBox _solverBox;
    private readonly TextBox _catalogBox;
    private readonly TextBox _astapExeBox;
    private readonly TextBox _astapCatalogBox;
    private readonly TextBox _astapScaleBox;
    private readonly StackPanel _starfixPanel;
    private readonly StackPanel _astapPanel;
    private readonly TextBlock _status;

    public PlateSolverSettingsWindow()
    {
        _cfg = SolverConfig.Load();
        bool astap = string.Equals(_cfg.PreferredSolver, "ASTAP", StringComparison.OrdinalIgnoreCase);

        Title = "Plate Solver";
        Width = 680;
        Height = 560;
        CanResize = false;
        Background = new SolidColorBrush(Color.Parse("#2e3440"));

        _solverBox = Field(_cfg.SolverExePath);
        _catalogBox = Field(_cfg.CatalogDir);
        _astapExeBox = Field(_cfg.AstapExePath);
        _astapCatalogBox = Field(_cfg.AstapCatalogDir);
        _astapScaleBox = new TextBox
        {
            Text = _cfg.AstapPixelScaleArcsec > 0 ? _cfg.AstapPixelScaleArcsec.ToString("0.###", CultureInfo.InvariantCulture) : "",
            Watermark = "(optional, arcsec/pixel)", FontFamily = new FontFamily("Arial"),
        };
        _status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Arial"), FontSize = 13,
            Margin = new Avalonia.Thickness(0, 8, 0, 0),
        };

        var panel = new StackPanel { Margin = new Avalonia.Thickness(20), Spacing = 6 };
        panel.Children.Add(Heading("Plate Solver"));
        panel.Children.Add(Hint("Choose which solver Plate Solve uses. StarFix is a directed Gaia "
                              + "solver; ASTAP is a local, self-contained solver with its own star "
                              + "database. Leave a path blank to auto-detect a standard install."));

        // Solver chooser.
        _starfixRadio = new RadioButton { Content = "StarFix", GroupName = "Solver", IsChecked = !astap, Foreground = Brushes.White };
        _astapRadio = new RadioButton { Content = "ASTAP", GroupName = "Solver", IsChecked = astap, Foreground = Brushes.White };
        _starfixRadio.IsCheckedChanged += (_, _) => UpdatePanels();
        _astapRadio.IsCheckedChanged += (_, _) => UpdatePanels();
        var radioRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Margin = new Avalonia.Thickness(0, 4, 0, 8) };
        radioRow.Children.Add(_starfixRadio);
        radioRow.Children.Add(_astapRadio);
        panel.Children.Add(radioRow);

        // StarFix section.
        _starfixPanel = new StackPanel { Spacing = 6 };
        _starfixPanel.Children.Add(Label("StarFix solver (solve.exe)"));
        _starfixPanel.Children.Add(PathRow(_solverBox, browseFolder: false, "Select StarFix's solver executable"));
        _starfixPanel.Children.Add(Label("Gaia catalog folder"));
        _starfixPanel.Children.Add(PathRow(_catalogBox, browseFolder: true, "Select the Gaia catalog folder"));
        panel.Children.Add(_starfixPanel);

        // ASTAP section.
        _astapPanel = new StackPanel { Spacing = 6 };
        _astapPanel.Children.Add(Label("ASTAP executable (astap.exe / astap_cli)"));
        _astapPanel.Children.Add(PathRow(_astapExeBox, browseFolder: false, "Select the ASTAP executable"));
        _astapPanel.Children.Add(Label("ASTAP star-database folder  (optional -- defaults to ASTAP's own folder)"));
        _astapPanel.Children.Add(PathRow(_astapCatalogBox, browseFolder: true, "Select the ASTAP star-database folder"));
        _astapPanel.Children.Add(Label("Image scale  (optional -- improves ASTAP's FOV hint)"));
        _astapPanel.Children.Add(_astapScaleBox);
        panel.Children.Add(_astapPanel);

        panel.Children.Add(_status);

        var saveBtn = new Button { Content = "Save", Padding = new Avalonia.Thickness(16, 4) };
        saveBtn.Click += (_, _) => { Save(); RefreshStatus(); };
        var closeBtn = new Button
        {
            Content = "Close", Padding = new Avalonia.Thickness(16, 4), Margin = new Avalonia.Thickness(8, 0, 0, 0),
        };
        closeBtn.Click += (_, _) => Close();
        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Avalonia.Thickness(0, 12, 0, 0),
        };
        btnRow.Children.Add(saveBtn);
        btnRow.Children.Add(closeBtn);
        panel.Children.Add(btnRow);

        Content = new ScrollViewer { Content = panel };
        UpdatePanels();
    }

    private void UpdatePanels()
    {
        bool astap = _astapRadio.IsChecked == true;
        _starfixPanel.IsVisible = !astap;
        _astapPanel.IsVisible = astap;
        RefreshStatus();
    }

    private static TextBlock Heading(string t) => new()
    {
        Text = t, FontFamily = new FontFamily("Arial"), FontSize = 20, FontWeight = FontWeight.Bold,
        Foreground = new SolidColorBrush(Color.Parse("#88c0d0")),
    };
    private static TextBlock Hint(string t) => new()
    {
        Text = t, FontFamily = new FontFamily("Arial"), FontSize = 13, FontStyle = FontStyle.Italic,
        Foreground = new SolidColorBrush(Color.Parse("#8892a0")), TextWrapping = TextWrapping.Wrap,
        Margin = new Avalonia.Thickness(0, 0, 0, 8),
    };
    private static TextBlock Label(string t) => new()
    {
        Text = t, FontFamily = new FontFamily("Arial"), FontSize = 13,
        Foreground = new SolidColorBrush(Color.Parse("#eceff4")), Margin = new Avalonia.Thickness(0, 6, 0, 0),
    };
    private static TextBox Field(string? v) => new()
    {
        Text = v ?? "", Watermark = "(auto-detect)", FontFamily = new FontFamily("Arial"),
    };

    private Control PathRow(TextBox box, bool browseFolder, string pickerTitle)
    {
        var browse = new Button { Content = "Browse", Margin = new Avalonia.Thickness(6, 0, 0, 0) };
        browse.Click += async (_, _) => await BrowseInto(box, browseFolder, pickerTitle);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(box, 0);
        Grid.SetColumn(browse, 1);
        grid.Children.Add(box);
        grid.Children.Add(browse);
        return grid;
    }

    private async Task BrowseInto(TextBox box, bool folder, string title)
    {
        var top = GetTopLevel(this);
        if (top is null) return;
        if (folder)
        {
            var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title, AllowMultiple = false,
            });
            if (dirs.Count > 0) box.Text = dirs[0].TryGetLocalPath() ?? box.Text;
        }
        else
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title, AllowMultiple = false,
            });
            if (files.Count > 0) box.Text = files[0].TryGetLocalPath() ?? box.Text;
        }
    }

    private void Save()
    {
        _cfg.PreferredSolver = _astapRadio.IsChecked == true ? "ASTAP" : "StarFix";
        _cfg.SolverExePath = Blank(_solverBox.Text);
        _cfg.CatalogDir = Blank(_catalogBox.Text);
        _cfg.AstapExePath = Blank(_astapExeBox.Text);
        _cfg.AstapCatalogDir = Blank(_astapCatalogBox.Text);
        _cfg.AstapPixelScaleArcsec =
            double.TryParse(_astapScaleBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0
                ? s : 0.0;
        _cfg.Save();
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private void RefreshStatus()
    {
        if (_astapRadio.IsChecked == true)
        {
            var exe = SolverLocatorService.FindAstapExe(_cfg);
            // Re-evaluate against the box's current text so status reflects an unsaved edit too.
            var typed = Blank(_astapExeBox.Text);
            var effective = typed ?? exe;
            bool found = effective is not null && System.IO.File.Exists(effective);
            string line = found ? $"found: {effective}"
                : effective is not null ? $"NOT found at: {effective}"
                : "NOT found (no ASTAP install auto-detected)";
            _status.Text = $"ASTAP: {line}\n"
                         + (found ? "Ready to plate solve with ASTAP. Its star database must be installed beside the executable."
                                  : "Plate solving with ASTAP is unavailable until the executable is found.");
            _status.Foreground = new SolidColorBrush(Color.Parse(found ? "#a3be8c" : "#ebcb8b"));
            return;
        }

        var cfg = new SolverConfig { SolverExePath = Blank(_solverBox.Text), CatalogDir = Blank(_catalogBox.Text) };
        var loc = SolverLocatorService.Locate(cfg);
        string solver = loc.SolverFound ? $"found: {loc.SolverExe}"
            : loc.SolverExe is not null ? $"NOT found at the path you set: {loc.SolverExe}"
            : "NOT found (no StarFix install auto-detected)";
        string catalog = loc.CatalogFound ? $"found: {loc.CatalogDir}"
            : loc.CatalogDir is not null ? $"NOT found (no pixel_*.npz) at the path you set: {loc.CatalogDir}"
            : "NOT found (no StarFix catalog auto-detected)";
        _status.Text = $"Solver: {solver}\nCatalog: {catalog}\n"
                     + (loc.Ready ? "Ready to plate solve with StarFix." : "Plate solving is unavailable until both are found.");
        _status.Foreground = new SolidColorBrush(Color.Parse(loc.Ready ? "#a3be8c" : "#ebcb8b"));
    }
}
