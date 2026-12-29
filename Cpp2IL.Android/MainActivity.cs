using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Widget;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Utils;
using Uri = Android.Net.Uri;
using Path = System.IO.Path;
using AndroidManifestPermission = Android.Manifest.Permission;

namespace Cpp2IL.Android;

/// <summary>
/// Cpp2IL for Android: pick an APK/XAPK/APKM file, or pick an already-installed app,
/// run Cpp2IL.Core on it in-process, and read the output from
/// Download/Cpp2IL/&lt;package name&gt; in the device's public Downloads folder.
/// </summary>
[Activity(Label = "Cpp2IL", MainLauncher = true, Exported = true, Theme = "@android:style/Theme.Material.NoActionBar")]
public class MainActivity : Activity
{
    private const int PickFileRequestCode = 1001;
    private const int StoragePermissionRequestCode = 1002;
    private const int MaxLogLinesBeforeTrim = 800;

    //Cpp2IL.Core's Logger is a set of static events, and the activity can be recreated
    //(rotation, process death) while the process - and the subscription - lives on.
    //Subscribe exactly once and forward to whichever activity instance is current.
    private static MainActivity? _currentInstance;
    private static bool _loggerAttached;

    private TextView _selectedFileTextView = null!;
    private Spinner _installedAppSpinner = null!;
    private CheckBox _unityOnlyCheckBox = null!;
    private Button _refreshInstalledButton = null!;
    private TextView _outputPathTextView = null!;
    private Spinner _outputFormatSpinner = null!;
    private readonly List<CheckBox> _processingLayerCheckBoxes = [];
    private CheckBox _lowMemoryCheckBox = null!;
    private Button _pickButton = null!;
    private Button _runButton = null!;
    private ProgressBar _progressBar = null!;
    private TextView _statusTextView = null!;
    private TextView _logTextView = null!;
    private ScrollView _logScrollView = null!;

    private string? _inputFilePath;
    private string? _inputDisplayName;
    private InstalledApp? _selectedInstalledApp;
    private List<InstalledApp> _installedApps = [];
    private string? _pendingInstalledPackageName;
    private int _installedAppsGeneration;
    private List<Cpp2IlOutputFormat> _availableFormats = [];
    private bool _formatsLoaded;
    private bool _isRunning;
    private int _logLineCount;

    private sealed class InstalledApp
    {
        public required string Label { get; init; }
        public required string PackageName { get; init; }

        /// <summary>Base APK first, then any split APKs of the installed app.</summary>
        public required IReadOnlyList<string> ApkPaths { get; init; }

        public bool HasLibIl2Cpp { get; init; }
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        _currentInstance = this;
        AttachLogger();

        _inputFilePath = savedInstanceState?.GetString("inputFilePath");
        _inputDisplayName = savedInstanceState?.GetString("inputDisplayName");
        _pendingInstalledPackageName = savedInstanceState?.GetString("installedPackageName");

        BuildUi();

        if (_inputFilePath != null)
            UpdateSelectedFileText();

        Logger.InfoNewline("Cpp2IL for Android ready. Pick an installed app below, or pick an APK/XAPK/APKM file.");

        RefreshInstalledApps();

        //Plugin initialisation scans assemblies; keep it off the UI thread.
        _ = Task.Run(() =>
        {
            try
            {
                var formats = Cpp2IlRunner.EnsureInitialized()
                    //A WASM binary can't be picked in this app (yet), so its formats would only mislead.
                    .Where(f => f.OutputFormatId is not ("wasmmappings" or "wasm_name_section"))
                    .ToList();

                RunOnUiThread(() =>
                {
                    _availableFormats = formats;
                    _formatsLoaded = true;

                    var labels = formats.Select(f => $"{f.OutputFormatId} — {f.OutputFormatName}").ToArray();
                    var adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem, labels);
                    adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
                    _outputFormatSpinner.Adapter = adapter;

                    //Start with the cheap, robust format: a full IL-recovery run over a whole
                    //game can take a very long time (and a lot of RAM) on a phone.
                    var defaultIndex = formats.FindIndex(f => f.OutputFormatId == "dummydll");
                    if (defaultIndex >= 0)
                        _outputFormatSpinner.SetSelection(defaultIndex);

                    UpdateRunButton();
                });
            }
            catch (Exception e)
            {
                RunOnUiThread(() => AppendLog($"Failed to initialise Cpp2IL: {e.Message}"));
            }
        });
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutString("inputFilePath", _inputFilePath);
        outState.PutString("inputDisplayName", _inputDisplayName);
        outState.PutString("installedPackageName", _selectedInstalledApp?.PackageName);
    }

    protected override void OnDestroy()
    {
        if (_currentInstance == this)
            _currentInstance = null;

        ReleaseWakeLock();
        base.OnDestroy();
    }

    private void BuildUi()
    {
        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
        };
        root.SetPadding(Dp(16), Dp(16), Dp(16), Dp(16));

        var pageScrollView = new ScrollView(this);
        pageScrollView.AddView(root);

        var title = new TextView(this)
        {
            Text = "Cpp2IL for Android",
        };
        title.SetTextSize(global::Android.Util.ComplexUnitType.Dip, 22);
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Normal);
        root.AddView(title);

        root.AddView(new TextView(this)
        {
            Text = "Reverse Unity IL2CPP games on-device: pick an installed app (or an APK/XAPK/APKM file), " +
                   "choose an output format, and press Run. Output lands in Download/Cpp2IL/<package name>.",
        });

        root.AddView(new TextView(this) { Text = "Installed apps:" }, TopMarginLayoutParams(16));

        _installedAppSpinner = new Spinner(this);
        _installedAppSpinner.ItemSelected += OnInstalledAppSelected;
        root.AddView(_installedAppSpinner);

        _unityOnlyCheckBox = new CheckBox(this)
        {
            Text = "Only show apps bundling libil2cpp.so (Unity games)",
            Checked = true,
        };
        root.AddView(_unityOnlyCheckBox, TopMarginLayoutParams(4));

        _refreshInstalledButton = new Button(this) { Text = "Refresh installed apps" };
        _refreshInstalledButton.Click += (_, _) => RefreshInstalledApps();
        root.AddView(_refreshInstalledButton, TopMarginLayoutParams(4));

        root.AddView(new TextView(this) { Text = "Or pick a file:" }, TopMarginLayoutParams(16));

        _pickButton = new Button(this) { Text = "Pick APK / XAPK / APKM" };
        _pickButton.Click += OnPickClicked;
        root.AddView(_pickButton, TopMarginLayoutParams(12));

        _selectedFileTextView = new TextView(this)
        {
            Text = "No file selected yet.",
        };
        root.AddView(_selectedFileTextView, TopMarginLayoutParams(8));

        root.AddView(new TextView(this) { Text = "Output format:" }, TopMarginLayoutParams(16));

        _outputFormatSpinner = new Spinner(this);
        root.AddView(_outputFormatSpinner);

        AddProcessingLayerCheckBox(root, "attributeinjector", "Attribute injector (adds Cpp2ILInjected attributes)", defaultChecked: false);
        AddProcessingLayerCheckBox(root, "attributeanalyzer", "Custom attribute analyzer (slow on large games)", defaultChecked: false);
        AddProcessingLayerCheckBox(root, "callanalyzer", "Call analyzer (needed for best IL recovery)", defaultChecked: false);

        _lowMemoryCheckBox = new CheckBox(this)
        {
            Text = "Low memory mode (recommended on phones)",
            Checked = true,
        };
        root.AddView(_lowMemoryCheckBox, TopMarginLayoutParams(8));

        _runButton = new Button(this) { Text = "Run Cpp2IL" };
        _runButton.Click += OnRunClicked;
        root.AddView(_runButton, TopMarginLayoutParams(12));

        _statusTextView = new TextView(this)
        {
            Text = "Idle - pick an installed app or a file above, then tap Run Cpp2IL.",
        };
        root.AddView(_statusTextView, TopMarginLayoutParams(8));

        _progressBar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Visibility = ViewStates.Gone,
            Indeterminate = true,
            Max = 100,
        };
        root.AddView(_progressBar, TopMarginLayoutParams(8));

        _outputPathTextView = new TextView(this)
        {
            Text = $"Output folder:\n{GetOutputRootDirectory()}",
        };
        _outputPathTextView.SetTextIsSelectable(true);
        root.AddView(_outputPathTextView, TopMarginLayoutParams(12));

        var copyOutputButton = new Button(this) { Text = "Copy output folder path" };
        copyOutputButton.Click += (_, _) =>
        {
            var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
            if (clipboard != null)
                clipboard.PrimaryClip = ClipData.NewPlainText("Cpp2IL output folder", GetOutputRootDirectory());
            AppendLog("Copied output folder path to the clipboard.");
        };
        root.AddView(copyOutputButton, TopMarginLayoutParams(8));

        root.AddView(new TextView(this) { Text = "Log:" }, TopMarginLayoutParams(16));

        _logTextView = new TextView(this)
        {
            Typeface = Typeface.Monospace,
        };
        _logTextView.SetTextSize(global::Android.Util.ComplexUnitType.Dip, 11);

        _logScrollView = new ScrollView(this);
        _logScrollView.AddView(_logTextView);
        var logLayoutParams = TopMarginLayoutParams(4);
        logLayoutParams.Height = Dp(280);
        root.AddView(_logScrollView, logLayoutParams);

        SetContentView(pageScrollView);
    }

    private void AddProcessingLayerCheckBox(LinearLayout root, string layerId, string label, bool defaultChecked)
    {
        var checkBox = new CheckBox(this)
        {
            Text = label,
            Checked = defaultChecked,
            Tag = layerId,
        };
        _processingLayerCheckBoxes.Add(checkBox);
        root.AddView(checkBox, TopMarginLayoutParams(4));
    }

    private LinearLayout.LayoutParams TopMarginLayoutParams(int topMarginDp)
    {
        return new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = Dp(topMarginDp),
        };
    }

    private int Dp(float value)
    {
        return (int)global::Android.Util.TypedValue.ApplyDimension(global::Android.Util.ComplexUnitType.Dip, value, Resources.DisplayMetrics);
    }

    /// <summary>
    /// Final destination shown to the user: public Downloads/Cpp2IL/&lt;package or file name&gt;.
    /// On API 29+ files are exported there through MediaStore (see ExportOutputToDownloads);
    /// below that we write there directly after a runtime permission grant.
    /// </summary>
    private string GetOutputRootDirectory() => GetPublicDownloadDirectory();

    private string GetPublicDownloadDirectory()
    {
        return Path.Combine(GetPublicDownloadsBase(), "Cpp2IL", GetPackageFolderName());
    }

    private string GetStagingOutputDirectory()
    {
        //Cpp2IL's output formats write many files by filesystem path, which scoped storage
        //does not allow into public Downloads on API 29+. On those versions we run into the
        //app-specific external files dir and then export file-by-file via MediaStore.
        var externalFilesDir = GetExternalFilesDir(null)?.AbsolutePath ?? CacheDir.AbsolutePath;
        return Path.Combine(externalFilesDir, "cpp2il_staging", GetPackageFolderName());
    }

    private string GetPublicDownloadsBase()
    {
        var downloadsDir = global::Android.OS.Environment.GetExternalStoragePublicDirectory(global::Android.OS.Environment.DirectoryDownloads);
        return downloadsDir?.AbsolutePath ?? "/storage/emulated/0/Download";
    }

    private string GetPackageFolderName()
    {
        if (_selectedInstalledApp != null)
            return SanitizeFolderName(_selectedInstalledApp.PackageName);

        if (_inputDisplayName != null)
            return SanitizeFolderName(Path.GetFileNameWithoutExtension(_inputDisplayName));

        return "unknown";
    }

    private static string SanitizeFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "unknown";

        var sanitized = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')).Trim('.', '_');
        return string.IsNullOrWhiteSpace(sanitized) ? "unknown" : sanitized;
    }

    private void UpdateOutputPathText()
    {
        if (_outputPathTextView != null)
            _outputPathTextView.Text = $"Output folder:\n{GetOutputRootDirectory()}";
    }

    private bool HasSelection() => _selectedInstalledApp != null || _inputFilePath != null;

    private IReadOnlyList<string> GetSelectedInputPaths()
    {
        if (_selectedInstalledApp != null)
            return _selectedInstalledApp.ApkPaths;

        return _inputFilePath != null ? [_inputFilePath] : Array.Empty<string>();
    }

    private string? GetSelectedInputDisplayName()
    {
        if (_selectedInstalledApp != null)
            return $"{_selectedInstalledApp.PackageName}.apk";

        return _inputDisplayName;
    }

    private void OnPickClicked(object? sender, EventArgs e)
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[]
        {
            "application/vnd.android.package-archive",
            "application/zip",
            "application/octet-stream",
        });
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);

        StartActivityForResult(intent, PickFileRequestCode);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);

        if (requestCode != PickFileRequestCode || resultCode != Result.Ok)
            return;

        var uri = data?.Data;
        if (uri == null)
            return;

        try
        {
            //Best effort: take a persistable grant so the Uri stays usable if the user
            //re-picks after a process restart. We copy the content immediately either way.
            ContentResolver?.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission);
        }
        catch (Exception)
        {
            //Some providers don't offer persistable grants; copying below makes that OK.
        }

        _ = Task.Run(() =>
        {
            try
            {
                var (displayName, localPath) = CopyPickedFileToCache(uri);

                RunOnUiThread(() =>
                {
                    _selectedInstalledApp = null;
                    _pendingInstalledPackageName = null;
                    _inputDisplayName = displayName;
                    _inputFilePath = localPath;
                    UpdateSelectedFileText();
                    UpdateRunButton();
                    AppendLog($"Selected {displayName} ({new FileInfo(localPath).Length / 1024 / 1024} MB)");
                });
            }
            catch (Exception copyException)
            {
                RunOnUiThread(() => AppendLog($"Failed to read the picked file: {copyException.Message}"));
            }
        });
    }

    private (string DisplayName, string LocalPath) CopyPickedFileToCache(Uri uri)
    {
        var displayName = GetDisplayName(uri) ?? "input.apk";

        //The Storage Access Framework gives us a content Uri, not a path - and Cpp2IL.Core
        //works with real files/streams. Copy into the cache dir under a sanitised version
        //of the original name (the extension matters: it selects APK vs XAPK handling).
        var inputDir = Path.Combine(CacheDir.AbsolutePath, "inputs");
        Directory.CreateDirectory(inputDir);

        var localName = string.Concat(displayName.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));
        if (string.IsNullOrWhiteSpace(Path.GetExtension(localName)))
            localName += ".apk";

        var localPath = Path.Combine(inputDir, localName);

        using var input = ContentResolver.OpenInputStream(uri) ?? throw new InvalidOperationException("Could not open the picked file.");
        using var output = File.Create(localPath);
        input.CopyTo(output);

        return (displayName, localPath);
    }

    private string? GetDisplayName(Uri uri)
    {
        try
        {
            //The trailing (string?)null pins this to the query(Uri, projection, selection,
            //selectionArgs, sortOrder) overload - the all-null call is ambiguous with the
            //Bundle-based overloads added in API 26.
            using var cursor = ContentResolver.Query(uri, null, null, null, (string?)null);
            if (cursor == null || !cursor.MoveToFirst())
                return null;

            //"_display_name"/"_size" are OpenableColumns.DisplayName/Size. Column names are
            //used directly to avoid depending on the generated constants classes.
            var nameIndex = cursor.GetColumnIndex("_display_name");
            return nameIndex >= 0 ? cursor.GetString(nameIndex) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async void OnRunClicked(object? sender, EventArgs e)
    {
        if (_isRunning)
            return;

        var inputPaths = GetSelectedInputPaths();
        if (inputPaths.Count == 0)
        {
            AppendLog("Pick an installed app, or an APK/XAPK/APKM file, first.");
            return;
        }

        var missingPath = inputPaths.FirstOrDefault(path => !File.Exists(path));
        if (missingPath != null)
        {
            AppendLog($"A selected input file is gone: {missingPath}. The app may have been uninstalled/updated, or Android cleared the cache - please select again.");
            _selectedInstalledApp = null;
            _inputFilePath = null;
            _inputDisplayName = null;
            UpdateSelectedFileText();
            UpdateRunButton();
            return;
        }

        var selectedPosition = _outputFormatSpinner.SelectedItemPosition;
        if (selectedPosition < 0 || selectedPosition >= _availableFormats.Count)
        {
            AppendLog("Cpp2IL is still initialising - try again in a moment.");
            return;
        }

        var packageFolderName = GetPackageFolderName();
        var useStagingDirectory = (int)Build.VERSION.SdkInt >= 29;

        if (!useStagingDirectory)
        {
            //Pre-API-29 we write straight into public Downloads, which needs the runtime
            //storage permission. Ask now; the user taps Run again after granting.
            if (CheckSelfPermission(AndroidManifestPermission.WriteExternalStorage) != Permission.Granted)
            {
                RequestPermissions([AndroidManifestPermission.WriteExternalStorage], StoragePermissionRequestCode);
                AppendLog("Storage permission is needed on this Android version to write to Download/Cpp2IL. Grant it, then tap Run again.");
                return;
            }
        }

        var outputRootForRun = useStagingDirectory
            ? GetStagingOutputDirectory()
            : GetPublicDownloadDirectory();

        var request = new Cpp2IlRunRequest
        {
            InputFilePaths = inputPaths,
            InputFileName = GetSelectedInputDisplayName(),
            ExtractionDirectory = Path.Combine(CacheDir.AbsolutePath, "extracted"),
            OutputRootDirectory = outputRootForRun,
            OutputFormatId = _availableFormats[selectedPosition].OutputFormatId,
            ProcessingLayerIds = _processingLayerCheckBoxes.Where(c => c.Checked).Select(c => (string)c.Tag!).ToList(),
            LowMemoryMode = _lowMemoryCheckBox.Checked,
            AbiPreference = ApkGameExtractor.AndroidAbiPreference,
            ProgressCallback = OnRunnerProgress,
        };

        SetRunningUi(true);
        SetStatus("Running... keep the app open - large games can take a while.");
        AcquireWakeLock();

        try
        {
            AppendLog($"Running Cpp2IL ({request.OutputFormatId}) on {request.InputFileName} - this can take a while on large games. Keep the app open.");

            await Task.Run(() =>
            {
                //Staging may hold a previous run's output for this package; clear it so the
                //MediaStore export below only exports this run's files.
                if (useStagingDirectory && Directory.Exists(outputRootForRun))
                    Directory.Delete(outputRootForRun, true);

                Cpp2IlRunner.Run(request);
            });

            if (useStagingDirectory)
            {
                var (exportedCount, failedCount) = await Task.Run(() => ExportOutputToDownloads(outputRootForRun, packageFolderName));
                var publicFolder = $"Download/Cpp2IL/{packageFolderName}";

                AppendLog($"Exported {exportedCount} file(s) to {publicFolder}." +
                          (failedCount > 0 ? $" {failedCount} file(s) failed to export - see log above." : ""));

                if (failedCount == 0)
                {
                    SetStatus($"Finished - {exportedCount} file(s) in {publicFolder}", isSuccess: true);
                    ShowToast($"Cpp2IL finished - output in {publicFolder}");
                }
                else
                {
                    SetStatus($"Finished with {failedCount} export failure(s) - see log.", isError: true);
                    ShowToast($"Cpp2IL finished with {failedCount} export failure(s) - see log.");
                }

                if (failedCount == 0)
                {
                    await Task.Run(() =>
                    {
                        try
                        {
                            if (Directory.Exists(outputRootForRun))
                                Directory.Delete(outputRootForRun, true);
                        }
                        catch (Exception)
                        {
                            //Best effort staging cleanup.
                        }
                    });
                }
                else
                {
                    AppendLog($"Staging copy kept at {outputRootForRun} (visible under Android/data as usual).");
                }
            }
            else
            {
                AppendLog($"Done. Output is in:\n{outputRootForRun}");
                SetStatus($"Finished - output in Download/Cpp2IL/{packageFolderName}", isSuccess: true);
                ShowToast($"Cpp2IL finished - output in Download/Cpp2IL/{packageFolderName}");
            }
        }
        catch (Exception runException)
        {
            AppendLog($"Failed: {runException.Message}");
            SetStatus($"Failed: {runException.Message}", isError: true);
            ShowToast($"Cpp2IL failed: {runException.Message}");
            Logger.ErrorNewline(runException.ToString());
        }
        finally
        {
            ReleaseWakeLock();
            SetRunningUi(false);
        }
    }

    private void SetRunningUi(bool running)
    {
        _isRunning = running;
        _progressBar.Visibility = running ? ViewStates.Visible : ViewStates.Gone;
        if (running)
        {
            _progressBar.Indeterminate = true;
            _progressBar.Progress = 0;
        }
        _pickButton.Enabled = !running;
        _refreshInstalledButton.Enabled = !running;
        _installedAppSpinner.Enabled = !running;
        UpdateRunButton();
    }

    private void UpdateRunButton()
    {
        _runButton.Enabled = !_isRunning && _formatsLoaded && HasSelection();
        _runButton.Text = _isRunning ? "Running..." : "Run Cpp2IL";
    }

    private void UpdateSelectedFileText()
    {
        if (_selectedInstalledApp != null)
        {
            var splitInfo = _selectedInstalledApp.ApkPaths.Count > 1
                ? $" ({_selectedInstalledApp.ApkPaths.Count - 1} split APK(s))"
                : "";
            _selectedFileTextView.Text = $"Selected installed app: {_selectedInstalledApp.Label} ({_selectedInstalledApp.PackageName}){splitInfo}";
        }
        else if (_inputFilePath != null)
        {
            _selectedFileTextView.Text = $"Selected file: {_inputDisplayName}";
        }
        else
        {
            _selectedFileTextView.Text = "No file or installed app selected yet.";
        }

        UpdateOutputPathText();
    }

    private void OnInstalledAppSelected(object? sender, AdapterView.ItemSelectedEventArgs e)
    {
        if (_isRunning)
            return;

        if (e.Position < 0 || e.Position >= _installedApps.Count)
            return;

        //Programmatic selection (e.g. restoring after rotation) also lands here, which is
        //exactly what we want - it (re)selects that app as the run input.
        _selectedInstalledApp = _installedApps[e.Position];
        _pendingInstalledPackageName = null;

        //An installed app selection overrides any picked file (and vice versa).
        _inputFilePath = null;
        _inputDisplayName = null;

        UpdateSelectedFileText();
        UpdateRunButton();
    }

    private async void RefreshInstalledApps()
    {
        if (_isRunning || _refreshInstalledButton == null)
            return;

        var generation = ++_installedAppsGeneration;
        var unityOnly = _unityOnlyCheckBox.Checked;

        _refreshInstalledButton.Enabled = false;
        _refreshInstalledButton.Text = "Loading apps...";
        AppendLog("Scanning installed apps" + (unityOnly ? " for libil2cpp.so (this opens every APK's table of contents - it can take a few seconds)..." : "..."));

        try
        {
            var apps = await Task.Run(() => LoadInstalledApps(unityOnly));

            if (generation != _installedAppsGeneration)
                return;

            RunOnUiThread(() =>
            {
                if (generation != _installedAppsGeneration)
                    return;

                _installedApps = apps;

                var labels = apps.Select(app =>
                    $"{app.Label} ({app.PackageName})" + (app.HasLibIl2Cpp ? " - libil2cpp.so" : "")).ToArray();
                var adapter = new ArrayAdapter<string>(this, global::Android.Resource.Layout.SimpleSpinnerItem, labels);
                adapter.SetDropDownViewResource(global::Android.Resource.Layout.SimpleSpinnerDropDownItem);
                _installedAppSpinner.Adapter = adapter;

                var restorePackageName = _pendingInstalledPackageName ?? _selectedInstalledApp?.PackageName;
                var restoreIndex = restorePackageName == null
                    ? -1
                    : apps.FindIndex(app => app.PackageName == restorePackageName);

                _pendingInstalledPackageName = null;

                if (restoreIndex >= 0)
                {
                    //Fires OnInstalledAppSelected, which updates the selection UI.
                    _installedAppSpinner.SetSelection(restoreIndex);
                }

                _refreshInstalledButton.Enabled = true;
                _refreshInstalledButton.Text = "Refresh installed apps";

                AppendLog($"Found {apps.Count} installed app(s)" + (unityOnly ? " bundling libil2cpp.so." : "."));

                UpdateSelectedFileText();
                UpdateRunButton();
            });
        }
        catch (Exception loadException)
        {
            if (generation != _installedAppsGeneration)
                return;

            RunOnUiThread(() =>
            {
                _refreshInstalledButton.Enabled = true;
                _refreshInstalledButton.Text = "Refresh installed apps";
                AppendLog($"Failed to list installed apps: {loadException.Message}");
            });
        }
    }

    private List<InstalledApp> LoadInstalledApps(bool unityOnly)
    {
        var result = new List<InstalledApp>();
        var packageManager = PackageManager;
        var installedApps = packageManager.GetInstalledApplications((PackageInfoFlags)0);

        if (installedApps == null)
            return result;

        foreach (var appInfo in installedApps)
        {
            try
            {
                var packageName = appInfo.PackageName;
                if (string.IsNullOrEmpty(packageName) || packageName == PackageName)
                    continue;

                //User apps only - system apps aren't Unity games, and there are hundreds of them.
                if ((appInfo.Flags & ApplicationInfoFlags.System) != 0)
                    continue;

                var sourceDir = appInfo.SourceDir;
                if (string.IsNullOrEmpty(sourceDir))
                    continue;

                var apkPaths = new List<string> { sourceDir };
                if (appInfo.SplitSourceDirs != null)
                {
                    foreach (var splitPath in appInfo.SplitSourceDirs)
                    {
                        if (!string.IsNullOrEmpty(splitPath))
                            apkPaths.Add(splitPath);
                    }
                }

                var hasLibIl2Cpp = apkPaths.Any(ApkContainsLibIl2Cpp);
                if (unityOnly && !hasLibIl2Cpp)
                    continue;

                string label;
                try
                {
                    label = packageManager.GetApplicationLabel(appInfo) ?? packageName;
                }
                catch (Exception)
                {
                    label = packageName;
                }

                result.Add(new InstalledApp
                {
                    Label = label,
                    PackageName = packageName,
                    ApkPaths = apkPaths,
                    HasLibIl2Cpp = hasLibIl2Cpp,
                });
            }
            catch (Exception)
            {
                //Skip apps whose info can't be read (removed mid-scan, permission quirks, ...).
            }
        }

        result.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private static bool ApkContainsLibIl2Cpp(string apkPath)
    {
        try
        {
            using var stream = File.OpenRead(apkPath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            return archive.Entries.Any(entry => entry.FullName.EndsWith("libil2cpp.so"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies a finished run's staging output into public Downloads/Cpp2IL/&lt;package&gt; via
    /// MediaStore - the only way an app targeting API 29+ can write there without the
    /// All Files Access permission. Existing files with the same name are kept by Android
    /// under a modified name, so re-runs don't clobber earlier dumps.
    /// </summary>
    private (int ExportedCount, int FailedCount) ExportOutputToDownloads(string stagingRoot, string packageFolderName)
    {
        var exportedCount = 0;
        var failedCount = 0;

        if (!Directory.Exists(stagingRoot))
            return (0, 0);

        foreach (var file in Directory.EnumerateFiles(stagingRoot, "*", SearchOption.AllDirectories))
        {
            try
            {
                var relativePath = Path.GetRelativePath(stagingRoot, file);
                var relativeDirectory = Path.GetDirectoryName(relativePath);
                var mediaRelativePath = $"Download/Cpp2IL/{packageFolderName}" +
                                        (string.IsNullOrEmpty(relativeDirectory)
                                            ? ""
                                            : "/" + relativeDirectory.Replace('\\', '/'));

                var values = new ContentValues();
                values.Put("_display_name", Path.GetFileName(file));
                values.Put("mime_type", GetMimeTypeForFile(file));
                values.Put("relative_path", mediaRelativePath);
                values.Put("is_pending", 1);

                var destinationUri = ContentResolver.Insert(MediaStore.Downloads.ExternalContentUri, values)
                                     ?? throw new InvalidOperationException("MediaStore.Insert returned no Uri for " + file);

                using (var outputStream = ContentResolver.OpenOutputStream(destinationUri)
                                           ?? throw new InvalidOperationException("Could not open an output stream for " + file))
                using (var inputStream = File.OpenRead(file))
                {
                    inputStream.CopyTo(outputStream);
                    outputStream.Flush();
                }

                var completedValues = new ContentValues();
                completedValues.Put("is_pending", 0);
                //The trailing casts pin this to the (uri, values, selection, selectionArgs)
                //overload - the all-null call is ambiguous with the Bundle overload.
                ContentResolver.Update(destinationUri, completedValues, (string?)null, (string[]?)null);

                exportedCount++;
            }
            catch (Exception exportException)
            {
                failedCount++;
                if (failedCount <= 3)
                    AppendLogFromAnyThread("Fail", "Downloads", $"Failed to export {file}: {exportException.Message}");
            }
        }

        return (exportedCount, failedCount);
    }

    private static string GetMimeTypeForFile(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".txt" or ".cs" or ".isil" => "text/plain",
            ".json" => "application/json",
            ".xml" => "text/xml",
            ".zip" => "application/zip",
            _ => "application/octet-stream",
        };
    }

    private void OnRunnerProgress(string label, int current, int total)
    {
        //Invoked from the runner's background thread. The activity may be gone by then
        //(rotation, back press), in which case there is nothing left to update.
        if (IsFinishing || (_isRunning == false))
            return;

        try
        {
            RunOnUiThread(() => ApplyProgress(label, current, total));
        }
        catch (Exception)
        {
            //Progress display is best-effort; the log view carries the details.
        }
    }

    private void ApplyProgress(string label, int current, int total)
    {
        if (total > 0)
        {
            _progressBar.Indeterminate = false;
            _progressBar.Max = Math.Max(total, 1);
            _progressBar.Progress = Math.Min(current, total);
            SetStatus($"{label}: {current} / {total}");
        }
        else
        {
            _progressBar.Indeterminate = true;
            SetStatus(label);
        }
    }

    private void SetStatus(string text, bool isError = false, bool isSuccess = false)
    {
        if (_statusTextView == null)
            return;

        _statusTextView.Text = text;
        //Colours kept dark enough for the light theme. This binding's
        //TextView.SetTextColor only takes a ColorStateList, and
        //ColorStateList.ValueOf takes an Android.Graphics.Color.
        var statusColor = isError
            ? new global::Android.Graphics.Color(0xB9, 0x1C, 0x1C)
            : isSuccess
                ? new global::Android.Graphics.Color(0x15, 0x80, 0x3D)
                : new global::Android.Graphics.Color(0x1F, 0x24, 0x30);
        _statusTextView.SetTextColor(global::Android.Content.Res.ColorStateList.ValueOf(statusColor));
    }

    private void ShowToast(string message)
    {
        try
        {
            Toast.MakeText(this, message, ToastLength.Long)?.Show();
        }
        catch (Exception)
        {
            //A toast is nice-to-have feedback; the status line and log carry the same message.
        }
    }

    private void AcquireWakeLock()
    {
        //Keep the screen (and therefore the CPU) awake while a run is in progress, so a
        //long dump isn't paused by the device dozing mid-run. This binding has no
        //WakeLockTypes enum for PowerManager.NewWakeLock, and KeepScreenOn needs no
        //permission - it simply stops the screen timing out while we're in the foreground.
        try
        {
            Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        }
        catch (Exception)
        {
            //Nice to have; never fail a run over it.
        }
    }

    private void ReleaseWakeLock()
    {
        try
        {
            Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
        }
        catch (Exception)
        {
            //Ignore - releasing is best effort.
        }
    }

    private static void AttachLogger()
    {
        if (_loggerAttached)
            return;

        _loggerAttached = true;

        Logger.InfoLog += (message, source) => _currentInstance?.AppendLogFromAnyThread("Info", source, message);
        Logger.WarningLog += (message, source) => _currentInstance?.AppendLogFromAnyThread("Warn", source, message);
        Logger.ErrorLog += (message, source) => _currentInstance?.AppendLogFromAnyThread("Fail", source, message);
        Logger.VerboseLog += (message, source) => _currentInstance?.AppendLogFromAnyThread("Verb", source, message);
    }

    private void AppendLogFromAnyThread(string level, string source, string message)
    {
        //Logger callbacks arrive on whatever thread Cpp2IL is running on.
        RunOnUiThread(() => AppendLog($"[{level}] [{source}] {message.TrimEnd('\r', '\n')}"));
    }

    private void AppendLog(string line)
    {
        if (_logTextView == null)
            return;

        //Mirror to logcat (tag: Cpp2IL) so a full log is available after the in-app log is trimmed.
        global::Android.Util.Log.Info("Cpp2IL", line);

        _logTextView.Append(line + "\n");
        _logLineCount += line.Count(c => c == '\n') + 1;

        if (_logLineCount > MaxLogLinesBeforeTrim)
        {
            //A whole-game dump produces a lot of log lines; cap what the TextView holds so
            //scrolling the log stays responsive. The full log is in logcat (tag: Cpp2IL).
            _logTextView.Text = "";
            _logLineCount = 0;
            _logTextView.Append(line + "\n");
            _logLineCount = 1;
        }

        _logScrollView.ScrollTo(0, int.MaxValue);
    }
}
