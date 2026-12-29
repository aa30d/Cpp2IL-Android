using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cpp2IL.Core;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Android;

/// <summary>Everything needed for one on-device Cpp2IL run.</summary>
public sealed class Cpp2IlRunRequest
{
    /// <summary>
    /// Real filesystem paths of the input APKs: a single picked APK/XAPK/APKM (already copied
    /// out of its <c>content://</c> Uri), or an installed app's base APK followed by its split APKs.
    /// </summary>
    public required IReadOnlyList<string> InputFilePaths { get; init; }

    /// <summary>Original file name of the picked file, used to tell single APKs from XAPK/APKM bundles.</summary>
    public string? InputFileName { get; init; }

    /// <summary>Scratch directory the APK contents are extracted into. Deleted when the run finishes.</summary>
    public required string ExtractionDirectory { get; init; }

    /// <summary>Real filesystem directory the selected output format writes into.</summary>
    public required string OutputRootDirectory { get; init; }

    /// <summary>Id of the output format to use, e.g. <c>dummydll</c> or <c>dll_il_recovery</c>.</summary>
    public required string OutputFormatId { get; init; }

    /// <summary>Ids of processing layers to run, in order. May be empty.</summary>
    public IReadOnlyList<string> ProcessingLayerIds { get; init; } = [];

    /// <summary>Enables Cpp2IL's low-memory mode (periodic forced collections). Recommended on mobile.</summary>
    public bool LowMemoryMode { get; init; } = true;

    /// <summary>
    /// Optional progress reporting: (stage label, current, total). A total of 0 means
    /// "indeterminate, just show the label" (used for extraction/loading/output stages);
    /// processing layers that report real counts pass their own current/total through.
    /// Invoked on the runner's background thread.
    /// </summary>
    public Action<string, int, int>? ProgressCallback { get; init; }

    /// <summary>ABIs to prefer when choosing a <c>libil2cpp.so</c> from the APK. Defaults to arm64-first.</summary>
    public IReadOnlyList<string>? AbiPreference { get; init; }
}

/// <summary>
/// Runs Cpp2IL.Core in-process on Android. This mirrors the pipeline of the desktop CLI's
/// <c>Program.MainWithArgs</c> (select output format, initialise LibCpp2IL from the extracted
/// files, pre-process/process processing layers, write output) minus everything a phone has
/// no equivalent of: command-line parsing, console interaction and <c>Environment.Exit</c> on
/// failure. Failures are thrown to the caller instead.
/// </summary>
public static class Cpp2IlRunner
{
    private static readonly object InitLock = new();
    private static bool _initialized;

    /// <summary>
    /// Initialises Cpp2IL's plugin manager exactly once for the process and returns the
    /// registered output formats (for populating a picker). Safe to call repeatedly and
    /// from any thread - the Android activity lives in a long-running process, unlike the
    /// single-shot desktop CLI.
    /// </summary>
    public static IReadOnlyList<Cpp2IlOutputFormat> EnsureInitialized()
    {
        lock (InitLock)
        {
            if (!_initialized)
            {
                //No loose plugin DLLs exist on Android: the built-in core plugin is compiled
                //into this app and found by Cpp2IlPluginManager's assembly scan. External
                //desktop plugins (Pdb, OrbisPkg, ...) are not supported on Android.
#pragma warning disable IL2026 // Plugins are loaded dynamically.
                Cpp2IlApi.Init(pluginsDir: null);
#pragma warning restore IL2026
                _initialized = true;
            }
        }

        return OutputFormatRegistry.AllOutputFormats;
    }

    /// <summary>
    /// Extracts the picked APK/XAPK, loads it with LibCpp2IL, runs the requested processing
    /// layers and writes the requested output format. Blocks until finished; call from a
    /// background thread. Progress is reported through Cpp2IL.Core's <see cref="Logger"/> events.
    /// </summary>
    /// <exception cref="InvalidDataException">The picked file is not a usable APK/XAPK/APKM.</exception>
    /// <exception cref="ArgumentException">Unknown output format or processing layer id.</exception>
    public static void Run(Cpp2IlRunRequest request)
    {
        EnsureInitialized();

        var start = DateTime.Now;
        Logger.InfoNewline($"Starting Cpp2IL run for {request.InputFileName ?? string.Join(", ", request.InputFilePaths)}");
        Logger.InfoNewline($"Output format: {request.OutputFormatId}, output directory: {request.OutputRootDirectory}");

        if (Directory.Exists(request.ExtractionDirectory))
            Directory.Delete(request.ExtractionDirectory, true);

        Directory.CreateDirectory(request.OutputRootDirectory);

        try
        {
            request.ProgressCallback?.Invoke(
                request.InputFilePaths.Count > 1 ? $"Extracting {request.InputFilePaths.Count} APKs (base + splits)..." : "Extracting APK...",
                0, 0);

            ExtractedApkGame extracted;
            var inputStreams = request.InputFilePaths.Select(File.OpenRead).ToList();
            try
            {
                extracted = inputStreams.Count == 1
                    ? ApkGameExtractor.Extract(
                        inputStreams[0],
                        request.ExtractionDirectory,
                        request.InputFileName,
                        request.AbiPreference ?? ApkGameExtractor.AndroidAbiPreference)
                    : ApkGameExtractor.ExtractFromMultipleApks(
                        inputStreams,
                        request.ExtractionDirectory,
                        request.AbiPreference ?? ApkGameExtractor.AndroidAbiPreference);
            }
            finally
            {
                foreach (var inputStream in inputStreams)
                    inputStream.Dispose();
            }

            Logger.InfoNewline($"Unity version: {extracted.UnityVersion}, binary: {extracted.BinaryEntryName}");
            request.ProgressCallback?.Invoke($"Loading game (Unity {extracted.UnityVersion})...", 0, 0);

            var outputFormat = OutputFormatRegistry.GetFormat(request.OutputFormatId);
            var runtimeArgs = new Cpp2IlRuntimeArgs
            {
                Valid = true,
                PathToAssembly = extracted.PathToAssembly,
                PathToMetadata = extracted.PathToMetadata,
                UnityVersion = extracted.UnityVersion,
                OutputFormats = [outputFormat],
                OutputRootDirectory = request.OutputRootDirectory,
                LowMemoryMode = request.LowMemoryMode,
                ProcessingLayersToRun = request.ProcessingLayerIds.Select(ProcessingLayerRegistry.GetById).ToList(),
            };

            //Cpp2IlApi holds the current app context in static state. Resetting in the
            //finally below matters on Android, where the process (and that static state)
            //outlives a single run - unlike the desktop CLI, which exits after one run.
            Cpp2IlApi.RuntimeOptions = runtimeArgs;
            try
            {
                outputFormat.OnOutputFormatSelected();

                Cpp2IlApi.InitializeLibCpp2Il(runtimeArgs.PathToAssembly, runtimeArgs.PathToMetadata, runtimeArgs.UnityVersion);

                if (runtimeArgs.LowMemoryMode)
                    GC.Collect();

                var appContext = Cpp2IlApi.CurrentAppContext!;

                //Pre-process, allowing layers to remove each other (mirrors Program.MainWithArgs)
                Logger.InfoNewline("Pre-processing processing layers...");
                var layers = runtimeArgs.ProcessingLayersToRun.ToList();
                foreach (var layer in layers.ToList())
                    layer.PreProcess(appContext, layers);

                Logger.InfoNewline("Invoking processing layers...");
                foreach (var layer in layers)
                {
                    var layerStart = DateTime.Now;
                    Logger.InfoNewline($"    {layer.Name}...");
                    request.ProgressCallback?.Invoke($"Running {layer.Name}...", 0, 0);
                    layer.Process(appContext, progressCallback: (current, total) =>
                        request.ProgressCallback?.Invoke(layer.Name, current, total));
                    Logger.InfoNewline($"    {layer.Name} finished in {(DateTime.Now - layerStart).TotalMilliseconds}ms");

                    if (runtimeArgs.LowMemoryMode)
                        GC.Collect();
                }

                request.ProgressCallback?.Invoke("Writing output...", 0, 0);
                Logger.InfoNewline($"Outputting as {outputFormat.OutputFormatName} to {runtimeArgs.OutputRootDirectory}...");
                var outputStart = DateTime.Now;
                outputFormat.DoOutput(appContext, runtimeArgs.OutputRootDirectory);
                Logger.InfoNewline($"Finished outputting in {(DateTime.Now - outputStart).TotalMilliseconds}ms");
            }
            finally
            {
                Cpp2IlApi.ResetInternalState();
                Cpp2IlApi.RuntimeOptions = null;
            }
        }
        finally
        {
            //The extracted libil2cpp.so/global-metadata.dat are bulky and live in the cache
            //directory, which the user cannot browse anyway - don't leave them behind.
            try
            {
                if (Directory.Exists(request.ExtractionDirectory))
                    Directory.Delete(request.ExtractionDirectory, true);
            }
            catch
            {
                //Best effort only.
            }
        }

        Logger.InfoNewline($"Done. Total execution time: {(DateTime.Now - start).TotalMilliseconds}ms");
    }
}
