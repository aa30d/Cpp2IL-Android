using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using AssetRipper.Primitives;
using Cpp2IL.Core.Logging;
using LibCpp2IL;

namespace Cpp2IL.Core.Utils;

/// <summary>
/// The files extracted from an APK (or XAPK/APKM bundle) by <see cref="ApkGameExtractor"/>,
/// along with the Unity version detected from the bundle.
/// </summary>
public sealed class ExtractedApkGame
{
    public ExtractedApkGame(string pathToAssembly, string pathToMetadata, UnityVersion unityVersion, string binaryEntryName, string metadataEntryName)
    {
        PathToAssembly = pathToAssembly;
        PathToMetadata = pathToMetadata;
        UnityVersion = unityVersion;
        BinaryEntryName = binaryEntryName;
        MetadataEntryName = metadataEntryName;
    }

    /// <summary>Path to the extracted <c>libil2cpp.so</c>.</summary>
    public string PathToAssembly { get; }

    /// <summary>Path to the extracted <c>global-metadata.dat</c>.</summary>
    public string PathToMetadata { get; }

    /// <summary>Unity version detected from <c>globalgamemanagers</c> or <c>data.unity3d</c> inside the bundle.</summary>
    public UnityVersion UnityVersion { get; }

    /// <summary>The name of the zip entry the binary was extracted from.</summary>
    public string BinaryEntryName { get; }

    /// <summary>The name of the zip entry the metadata was extracted from.</summary>
    public string MetadataEntryName { get; }
}

/// <summary>
/// Extracts everything Cpp2IL needs (<c>libil2cpp.so</c>, <c>global-metadata.dat</c> and the
/// Unity version) from a single APK or an XAPK/APKM bundle, given a readable stream.
///
/// This is the stream-based extraction previously inlined in the command-line frontend's
/// <c>HandleSingleApk</c>/<c>HandleXapk</c> methods, factored into Core so that non-console
/// hosts - in particular the Android app in <c>Cpp2IL.Android</c>, which gets an Android
/// <c>content://</c> stream rather than a filesystem path - can reuse exactly the same logic
/// as the desktop CLI. The extracted files are always written to the fixed file names
/// <c>libil2cpp.so</c> and <c>global-metadata.dat</c> inside the supplied output directory;
/// zip entry names are never used as filesystem paths, so a malicious zip cannot escape
/// the output directory (zip-slip).
/// </summary>
public static class ApkGameExtractor
{
    /// <summary>
    /// ABI preference historically used by the desktop CLI for single APKs: x86/x86_64 first
    /// (those binaries historically ran the widest range of games under emulation and in CI).
    /// </summary>
    public static readonly string[] DesktopAbiPreference = ["x86_64", "x86", "arm64-v8a", "armeabi-v7a"];

    /// <summary>
    /// ABI preference for running on an Android device itself: prefer the device's own
    /// architecture first, so a universal APK yields the right <c>libil2cpp.so</c> to parse.
    /// </summary>
    public static readonly string[] AndroidAbiPreference = ["arm64-v8a", "armeabi-v7a", "x86_64", "x86"];

    /// <summary>
    /// Dispatches to <see cref="ExtractBundle"/> for <c>.xapk</c>/<c>.apkm</c> file names and to
    /// <see cref="ExtractSingleApk"/> otherwise.
    /// </summary>
    public static ExtractedApkGame Extract(Stream stream, string outputDirectory, string? fileNameHint = null, IEnumerable<string>? abiPreference = null)
    {
        var extension = Path.GetExtension(fileNameHint ?? string.Empty);
        if (extension.Equals(".xapk", StringComparison.OrdinalIgnoreCase) || extension.Equals(".apkm", StringComparison.OrdinalIgnoreCase))
            return ExtractBundle(stream, outputDirectory, abiPreference);

        return ExtractSingleApk(stream, outputDirectory, abiPreference);
    }

    /// <summary>
    /// Extracts <c>libil2cpp.so</c>, <c>global-metadata.dat</c> and the Unity version from a single APK.
    /// </summary>
    /// <param name="apkStream">The APK to read. Not disposed by this method.</param>
    /// <param name="outputDirectory">Directory the two files are extracted into. Created if it does not exist.</param>
    /// <param name="abiPreference">Android ABIs to look for under <c>lib/</c>, in preference order. Defaults to <see cref="DesktopAbiPreference"/>.</param>
    /// <exception cref="InvalidDataException">A required entry was not found in the APK.</exception>
    public static ExtractedApkGame ExtractSingleApk(Stream apkStream, string outputDirectory, IEnumerable<string>? abiPreference = null)
    {
        abiPreference ??= DesktopAbiPreference;
        const string source = "APK";

        Logger.InfoNewline("Attempting to extract required files from APK...", source);

        using var zipArchive = new ZipArchive(apkStream, ZipArchiveMode.Read, leaveOpen: true);

        var globalMetadata = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("assets/bin/Data/Managed/Metadata/global-metadata.dat"))
                             ?? zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("global-metadata.dat"));
        var binary = FindBinaryEntry(zipArchive, abiPreference);

        if (binary == null)
            throw new InvalidDataException("Could not find libil2cpp.so inside the apk.");
        if (globalMetadata == null)
            throw new InvalidDataException("Could not find global-metadata.dat inside the apk");

        var unityVersion = ReadUnityVersionFromBundle(zipArchive, source);

        return ExtractEntries(binary, globalMetadata, unityVersion, outputDirectory, source);
    }

    /// <summary>
    /// Extracts from an XAPK/APKM bundle: the <c>libil2cpp.so</c> lives in an architecture-specific
    /// <c>config.&lt;abi&gt;.apk</c>, while the metadata and version files live in the base APK.
    /// </summary>
    /// <param name="bundleStream">The XAPK/APKM to read. Not disposed by this method.</param>
    /// <param name="outputDirectory">Directory the two files are extracted into. Created if it does not exist.</param>
    /// <param name="abiPreference">Android ABIs to look for, in preference order. Defaults to <see cref="DesktopAbiPreference"/>.</param>
    /// <exception cref="InvalidDataException">A required entry was not found in the bundle.</exception>
    public static ExtractedApkGame ExtractBundle(Stream bundleStream, string outputDirectory, IEnumerable<string>? abiPreference = null)
    {
        abiPreference ??= DesktopAbiPreference;
        var abiPreferenceList = abiPreference.ToList();
        const string source = "XAPK";

        Logger.InfoNewline("Attempting to extract required files from XAPK...", source);

        using var xapkZip = new ZipArchive(bundleStream, ZipArchiveMode.Read, leaveOpen: true);

        var configApks = xapkZip.Entries.Where(e => e.FullName.Contains("config.") && e.FullName.EndsWith(".apk")).ToList();

        ZipArchiveEntry? configApk = null;
        foreach (var abi in abiPreferenceList)
        {
            //Config APKs name the ABI with underscores (config.arm64_v8a.apk); also allow the
            //bare architecture token (config.arm64.apk) as older bundles did.
            var tokens = new[] { abi.Replace('-', '_'), abi.Split('-')[0] };
            configApk = configApks.FirstOrDefault(e => tokens.Any(t => e.FullName.Contains(t)));
            if (configApk != null)
                break;
        }

        configApk ??= configApks.FirstOrDefault();

        //Try for base.apk, else find any apk that isn't the config apk
        var mainApk = xapkZip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".apk") && e.FullName.Contains("base.apk"))
                      ?? xapkZip.Entries.FirstOrDefault(e => e != configApk && e.FullName.EndsWith(".apk"));

        Logger.InfoNewline($"Identified APKs inside XAPK - config: {configApk?.FullName}, mainPackage: {mainApk?.FullName}", source);

        if (configApk == null)
            throw new InvalidDataException("Could not find a config apk inside the XAPK");
        if (mainApk == null)
            throw new InvalidDataException("Could not find a main apk inside the XAPK");

        using var configZip = new ZipArchive(configApk.Open(), ZipArchiveMode.Read);
        using var mainZip = new ZipArchive(mainApk.Open(), ZipArchiveMode.Read);

        var binary = FindBinaryEntry(configZip, abiPreferenceList)
                     ?? configZip.Entries.FirstOrDefault(e => e.FullName.EndsWith("libil2cpp.so"));
        var globalMetadata = mainZip.Entries.FirstOrDefault(e => e.FullName.EndsWith("assets/bin/Data/Managed/Metadata/global-metadata.dat"))
                             ?? mainZip.Entries.FirstOrDefault(e => e.FullName.EndsWith("global-metadata.dat"));

        if (binary == null)
            throw new InvalidDataException("Could not find libil2cpp.so inside the config APK");
        if (globalMetadata == null)
            throw new InvalidDataException("Could not find global-metadata.dat inside the main APK");

        var unityVersion = ReadUnityVersionFromBundle(mainZip, source, "main APK");

        //ExtractEntries opens the entries, which requires the owning archives to still be
        //alive, so it is called (and returns plain file paths) before the using blocks end.
        return ExtractEntries(binary, globalMetadata, unityVersion, outputDirectory, source);
    }

    /// <summary>
    /// Extracts from several APKs at once: an installed app's base APK plus its split APKs.
    /// Android app bundles often put <c>libil2cpp.so</c> only in an architecture config split
    /// (<c>config.arm64_v8a.apk</c>) while the metadata lives in the base APK, so the binary,
    /// metadata and Unity version are each searched for across all supplied APKs (in the given
    /// order, base first) instead of having to live in the same file.
    /// </summary>
    /// <param name="apkStreams">The APKs to read, base APK first. Not disposed by this method.</param>
    /// <param name="outputDirectory">Directory the two files are extracted into. Created if it does not exist.</param>
    /// <param name="abiPreference">Android ABIs to look for under <c>lib/</c>, in preference order. Defaults to <see cref="DesktopAbiPreference"/>.</param>
    /// <exception cref="InvalidDataException">A required entry could not be found in any of the APKs.</exception>
    public static ExtractedApkGame ExtractFromMultipleApks(IReadOnlyList<Stream> apkStreams, string outputDirectory, IEnumerable<string>? abiPreference = null)
    {
        if (apkStreams == null || apkStreams.Count == 0)
            throw new InvalidDataException("No APKs were supplied to extract from.");

        if (apkStreams.Count == 1)
            return ExtractSingleApk(apkStreams[0], outputDirectory, abiPreference);

        abiPreference ??= DesktopAbiPreference;
        var abiPreferenceList = abiPreference.ToList();
        const string source = "APK";

        Logger.InfoNewline($"Attempting to extract required files from {apkStreams.Count} APKs (base + splits)...", source);

        var archives = new List<ZipArchive>();
        try
        {
            foreach (var apkStream in apkStreams)
                archives.Add(new ZipArchive(apkStream, ZipArchiveMode.Read, leaveOpen: true));

            ZipArchiveEntry? binary = null;
            var binaryApkIndex = -1;

            //ABI preference is global across all APKs: an arm64 split should win over an
            //armeabi one even if the armeabi binary sits in an earlier archive.
            foreach (var abi in abiPreferenceList)
            {
                for (var i = 0; i < archives.Count && binary == null; i++)
                {
                    binary = archives[i].Entries.FirstOrDefault(e => e.FullName.EndsWith($"lib/{abi}/libil2cpp.so"));
                    if (binary != null)
                        binaryApkIndex = i;
                }

                if (binary != null)
                    break;
            }

            if (binary == null)
            {
                for (var i = 0; i < archives.Count && binary == null; i++)
                {
                    binary = archives[i].Entries.FirstOrDefault(e => e.FullName.EndsWith("libil2cpp.so"));
                    if (binary != null)
                        binaryApkIndex = i;
                }
            }

            ZipArchiveEntry? globalMetadata = null;
            foreach (var archive in archives)
            {
                globalMetadata = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("assets/bin/Data/Managed/Metadata/global-metadata.dat"));
                if (globalMetadata != null)
                    break;
            }

            if (globalMetadata == null)
            {
                foreach (var archive in archives)
                {
                    globalMetadata = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("global-metadata.dat"));
                    if (globalMetadata != null)
                        break;
                }
            }

            if (binary == null)
                throw new InvalidDataException("Could not find libil2cpp.so inside any of the apks.");
            if (globalMetadata == null)
                throw new InvalidDataException("Could not find global-metadata.dat inside any of the apks");

            var unityVersion = default(UnityVersion);
            var foundVersion = false;
            foreach (var archive in archives)
            {
                if (TryReadUnityVersionFromBundle(archive, source, out unityVersion))
                {
                    foundVersion = true;
                    break;
                }
            }

            if (!foundVersion)
                throw new InvalidDataException("Could not find globalgamemanagers or data.unity3d inside any of the apks");

            Logger.InfoNewline($"libil2cpp.so is in APK #{binaryApkIndex} of {archives.Count} ({binary.FullName})", source);

            return ExtractEntries(binary, globalMetadata, unityVersion, outputDirectory, source);
        }
        finally
        {
            for (var i = archives.Count - 1; i >= 0; i--)
                archives[i].Dispose();
        }
    }

    private static ExtractedApkGame ExtractEntries(ZipArchiveEntry binary, ZipArchiveEntry globalMetadata, UnityVersion unityVersion, string outputDirectory, string source)
    {
        Directory.CreateDirectory(outputDirectory);

        var tempFileBinary = Path.Combine(outputDirectory, "libil2cpp.so");
        var tempFileMeta = Path.Combine(outputDirectory, "global-metadata.dat");

        Logger.InfoNewline($"Extracting {source}/{binary.FullName} to {tempFileBinary}", source);
        ExtractEntryToFile(binary, tempFileBinary);
        Logger.InfoNewline($"Extracting {source}/{globalMetadata.FullName} to {tempFileMeta}", source);
        ExtractEntryToFile(globalMetadata, tempFileMeta);

        Logger.InfoNewline($"Determined game's unity version to be {unityVersion}", source);

        return new ExtractedApkGame(tempFileBinary, tempFileMeta, unityVersion, binary.FullName, globalMetadata.FullName);
    }

    private static void ExtractEntryToFile(ZipArchiveEntry entry, string destinationPath)
    {
        //Fixed destinations in a caller-controlled directory; never derive the path from the entry name.
        if (File.Exists(destinationPath))
            File.Delete(destinationPath);

        entry.ExtractToFile(destinationPath);
    }

    private static ZipArchiveEntry? FindBinaryEntry(ZipArchive zipArchive, IEnumerable<string> abiPreference)
    {
        ZipArchiveEntry? binary = null;

        foreach (var abi in abiPreference)
        {
            binary = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith($"lib/{abi}/libil2cpp.so"));
            if (binary != null)
                break;
        }

        //Last resort for unusual layouts (e.g. no ABI directory): any libil2cpp.so in the archive.
        binary ??= zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("libil2cpp.so"));

        return binary;
    }

    private static UnityVersion ReadUnityVersionFromBundle(ZipArchive zipArchive, string source, string containerDescription = "apk")
    {
        if (TryReadUnityVersionFromBundle(zipArchive, source, out var unityVersion))
            return unityVersion;

        throw new InvalidDataException($"Could not find globalgamemanagers or data.unity3d inside the {containerDescription}");
    }

    private static bool TryReadUnityVersionFromBundle(ZipArchive zipArchive, string source, out UnityVersion unityVersion)
    {
        var globalgamemanagers = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("assets/bin/Data/globalgamemanagers"))
                                 ?? zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("globalgamemanagers"));
        var dataUnity3d = zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("assets/bin/Data/data.unity3d"))
                          ?? zipArchive.Entries.FirstOrDefault(e => e.FullName.EndsWith("data.unity3d"));

        if (globalgamemanagers == null && dataUnity3d == null)
        {
            unityVersion = default;
            return false;
        }

        if (globalgamemanagers != null)
        {
            Logger.InfoNewline("Reading globalgamemanagers to determine unity version...", source);

            var ggmBytes = new byte[0x40];
            using var ggmStream = globalgamemanagers.Open();
            ReadExactly(ggmStream, ggmBytes, 0, ggmBytes.Length);

            unityVersion = LibCpp2IlMain.GetVersionFromGlobalGameManagers(ggmBytes);
            return true;
        }

        Logger.InfoNewline("Reading data.unity3d to determine unity version...", source);
        using var du3dStream = dataUnity3d!.Open();
        unityVersion = LibCpp2IlMain.GetVersionFromDataUnity3D(du3dStream);
        return true;
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)
    {
        //Stream.ReadExactly does not exist on netstandard2.0, which Cpp2IL.Core still targets.
        var totalRead = 0;
        while (totalRead < count)
        {
            var bytesRead = stream.Read(buffer, offset + totalRead, count - totalRead);
            if (bytesRead == 0)
                throw new EndOfStreamException("Could not read enough bytes from stream");

            totalRead += bytesRead;
        }
    }
}
