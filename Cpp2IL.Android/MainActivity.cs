using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Utils;
using Uri = Android.Net.Uri;

namespace Cpp2IL.Android;

/// <summary>
/// Cpp2IL for Android: pick an APK/XAPK/APKM with the Storage Access Framework, run
/// Cpp2IL.Core on it in-process, and read the output from the app's external files
/// directory. No broad storage or network permission is needed for any of that.
/// </summary>
[Activity(Label = "Cpp2IL", MainLauncher = true, Exported = true, Theme = "@android:style/Theme.Material.NoActionBar")]
public class MainActivity : Activity
{
    private const int PickFileRequestCode = 1001;
    private const int MaxLogLinesBeforeTrim = 800;

    //Cpp2IL.Core's Logger is a set of static events, and the activity can be recreated
    //(rotation, process death) while the process - and the subscription - lives on.
    //Subscribe exactly once and forward to whichever activity instance is current.
    private static MainActivity? _currentInstance;
    private static bool _loggerAttached;

    private TextView _selectedFileTextView = null!;
    private Spinner _outputFormatSpinner = null!;
    private readonly List<CheckBox> _processingLayerCheckBoxes = [];
    private CheckBox _lowMemoryCheckBox = null!;
    private Button _pickButton = null!;
    private Button _runButton = null!;
    private ProgressBar _progressBar = null!;
    private TextView _logTextView = null!;
    private ScrollView _logScrollView = null!;

    private string? _inputFilePath;
    private string? _inputDisplayName;
    private List<Cpp2IlOutputFormat> _availableFormats = [];
    private bool _formatsLoaded;
    private bool _isRunning;
    private int _logLineCount;
    private PowerManager.WakeLock? _wakeLock;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        _currentInstance = this;
        AttachLogger();

        _inputFilePath = savedInstanceState?.GetString("inputFilePath");
        _inputDisplayName = savedInstanceState?.GetString("inputDisplayName");

        BuildUi();

        if (_inputFilePath != null)
            UpdateSelectedFileText();

        Logger.InfoNewline("Cpp2IL for Android ready. Pick an APK, XAPK or APKM to get started.");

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
                    var adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, labels);
                    adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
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
        title.SetTextSize(Android.Util.ComplexUnitType.Dip, 22);
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Normal);
        root.AddView(title);

        root.AddView(new TextView(this)
        {
            Text = "Reverse Unity IL2CPP games on-device: pick a game APK (or XAPK/APKM bundle), " +
                   "choose an output format, and press Run. Output is written to the folder shown below.",
        });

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

        _progressBar = new ProgressBar(this)
        {
            Visibility = ViewStates.Gone,
        };
        root.AddView(_progressBar, TopMarginLayoutParams(8));

        var outputPathTextView = new TextView(this)
        {
            Text = $"Output folder:\n{GetOutputRootDirectory()}",
        };
        outputPathTextView.SetTextIsSelectable(true);
        root.AddView(outputPathTextView, TopMarginLayoutParams(12));

        var copyOutputButton = new Button(this) { Text = "Copy output folder path" };
        copyOutputButton.Click += (_, _) =>
        {
            var clipboard = (ClipboardManager?)GetSystemService(ClipboardService);
            clipboard?.SetPrimaryClip(ClipData.NewPlainText("Cpp2IL output folder", GetOutputRootDirectory()));
            AppendLog("Copied output folder path to the clipboard.");
        };
        root.AddView(copyOutputButton, TopMarginLayoutParams(8));

        root.AddView(new TextView(this) { Text = "Log:" }, TopMarginLayoutParams(16));

        _logTextView = new TextView(this)
        {
            Typeface = Typeface.Monospace,
        };
        _logTextView.SetTextSize(Android.Util.ComplexUnitType.Dip, 11);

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
        return (int)Android.Util.TypedValue.ApplyDimension(Android.Util.ComplexUnitType.Dip, value, Resources.DisplayMetrics);
    }

    private string GetOutputRootDirectory()
    {
        //The app-specific external files dir needs no permission, is a real filesystem path
        //Cpp2IL's output formats can write to, and is visible over USB / in Files as
        //Android/data/dev.samboy063.cpp2il/files/cpp2il_out
        var externalFilesDir = GetExternalFilesDir(null)?.AbsolutePath;
        var baseDir = externalFilesDir ?? CacheDir?.AbsolutePath ?? "/data/local/tmp";
        return Path.Combine(baseDir, "cpp2il_out");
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

        if (_inputFilePath == null || _inputDisplayName == null)
        {
            AppendLog("Pick an APK/XAPK/APKM first.");
            return;
        }

        if (!File.Exists(_inputFilePath))
        {
            AppendLog("The copied input file is gone (Android may have cleared the cache). Please pick the file again.");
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

        var request = new Cpp2IlRunRequest
        {
            InputFilePath = _inputFilePath,
            InputFileName = _inputDisplayName,
            ExtractionDirectory = Path.Combine(CacheDir.AbsolutePath, "extracted"),
            OutputRootDirectory = GetOutputRootDirectory(),
            OutputFormatId = _availableFormats[selectedPosition].OutputFormatId,
            ProcessingLayerIds = _processingLayerCheckBoxes.Where(c => c.Checked).Select(c => (string)c.Tag!).ToList(),
            LowMemoryMode = _lowMemoryCheckBox.Checked,
            AbiPreference = ApkGameExtractor.AndroidAbiPreference,
        };

        SetRunningUi(true);
        AcquireWakeLock();

        try
        {
            AppendLog($"Running Cpp2IL ({request.OutputFormatId}) on {request.InputFileName} - this can take a while on large games. Keep the app open.");

            await Task.Run(() => Cpp2IlRunner.Run(request));

            AppendLog($"Done. Output is in:\n{request.OutputRootDirectory}");
        }
        catch (Exception runException)
        {
            AppendLog($"Failed: {runException.Message}");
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
        _pickButton.Enabled = !running;
        UpdateRunButton();
    }

    private void UpdateRunButton()
    {
        _runButton.Enabled = !_isRunning && _formatsLoaded && _inputFilePath != null;
        _runButton.Text = _isRunning ? "Running..." : "Run Cpp2IL";
    }

    private void UpdateSelectedFileText()
    {
        _selectedFileTextView.Text = _inputFilePath == null
            ? "No file selected yet."
            : $"Selected: {_inputDisplayName}";
    }

    private void AcquireWakeLock()
    {
        try
        {
            var powerManager = (PowerManager?)GetSystemService(PowerService);
            _wakeLock ??= powerManager?.NewWakeLock(WakeLockTypes.Partial, "Cpp2IL:Dump");
            //Bound the lock so a forgotten run can never keep the phone awake forever.
            _wakeLock?.Acquire(4 * 60 * 60 * 1000L);
        }
        catch (Exception)
        {
            //A wake lock is nice to have; never fail a run over it.
        }
    }

    private void ReleaseWakeLock()
    {
        try
        {
            if (_wakeLock?.IsHeld == true)
                _wakeLock.Release();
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
        Android.Util.Log.Info("Cpp2IL", line);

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
