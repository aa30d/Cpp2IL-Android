using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Tests;

/// <summary>
/// Tests for the stream-based APK/XAPK extraction shared by the desktop CLI and the Android app.
/// The payloads are dummy bytes - extraction only cares about entry names and contents, and the
/// Unity version is read from a synthetic globalgamemanagers header.
/// </summary>
public class ApkGameExtractorTests
{
    private static readonly byte[] BinarySentinel = Encoding.UTF8.GetBytes("fake-libil2cpp");
    private static readonly byte[] MetadataSentinel = Encoding.UTF8.GetBytes("fake-global-metadata");

    private readonly string _outputDir = Path.Combine(Path.GetTempPath(), "cpp2il_apk_tests_" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_outputDir))
            Directory.Delete(_outputDir, true);
    }

    [Test]
    public void SingleApkExtractsPreferredAbiAndUnityVersion()
    {
        using var apk = CreateZip(
            ("lib/armeabi-v7a/libil2cpp.so", Encoding.UTF8.GetBytes("armv7-binary")),
            ("lib/arm64-v8a/libil2cpp.so", BinarySentinel),
            ("lib/x86_64/libil2cpp.so", Encoding.UTF8.GetBytes("x64-binary")),
            ("assets/bin/Data/Managed/Metadata/global-metadata.dat", MetadataSentinel),
            ("assets/bin/Data/globalgamemanagers", GlobalGameManagersBytes("2022.3.35f1"))
        );

        var extracted = ApkGameExtractor.ExtractSingleApk(apk, _outputDir, ApkGameExtractor.AndroidAbiPreference);

        Assert.That(File.ReadAllBytes(extracted.PathToAssembly), Is.EqualTo(BinarySentinel));
        Assert.That(File.ReadAllBytes(extracted.PathToMetadata), Is.EqualTo(MetadataSentinel));
        Assert.That(extracted.BinaryEntryName, Is.EqualTo("lib/arm64-v8a/libil2cpp.so"));
        Assert.That(extracted.UnityVersion.Major, Is.EqualTo(2022));
        Assert.That(extracted.UnityVersion.Minor, Is.EqualTo(3));
        Assert.That(extracted.UnityVersion.Build, Is.EqualTo(35));
    }

    [Test]
    public void SingleApkFallsBackToAnyLibIl2CppEntry()
    {
        using var apk = CreateZip(
            ("somewhere/libil2cpp.so", BinarySentinel),
            ("assets/bin/Data/Managed/Metadata/global-metadata.dat", MetadataSentinel),
            ("assets/bin/Data/globalgamemanagers", GlobalGameManagersBytes("2019.4.34f1"))
        );

        var extracted = ApkGameExtractor.ExtractSingleApk(apk, _outputDir);

        Assert.That(File.ReadAllBytes(extracted.PathToAssembly), Is.EqualTo(BinarySentinel));
        Assert.That(extracted.UnityVersion.Equals(2019, 4, 34), Is.True);
    }

    [Test]
    public void SingleApkWithoutMetadataThrows()
    {
        using var apk = CreateZip(
            ("lib/arm64-v8a/libil2cpp.so", BinarySentinel),
            ("assets/bin/Data/globalgamemanagers", GlobalGameManagersBytes("2022.3.35f1"))
        );

        Assert.Throws<InvalidDataException>(() => ApkGameExtractor.ExtractSingleApk(apk, _outputDir));
    }

    [Test]
    public void SingleApkWithoutLibIl2CppThrows()
    {
        using var apk = CreateZip(
            ("assets/bin/Data/Managed/Metadata/global-metadata.dat", MetadataSentinel),
            ("assets/bin/Data/globalgamemanagers", GlobalGameManagersBytes("2022.3.35f1"))
        );

        Assert.Throws<InvalidDataException>(() => ApkGameExtractor.ExtractSingleApk(apk, _outputDir));
    }

    [Test]
    public void XapkExtractsBinaryFromConfigApkAndMetadataFromBaseApk()
    {
        using var configApk = CreateZip(
            ("lib/arm64-v8a/libil2cpp.so", BinarySentinel)
        );
        using var baseApk = CreateZip(
            ("assets/bin/Data/Managed/Metadata/global-metadata.dat", MetadataSentinel),
            ("assets/bin/Data/globalgamemanagers", GlobalGameManagersBytes("6000.0.23f1"))
        );

        using var xapk = CreateZip(
            ("config.arm64_v8a.apk", configApk.ToArray()),
            ("base.apk", baseApk.ToArray())
        );

        var extracted = ApkGameExtractor.ExtractBundle(xapk, _outputDir, ApkGameExtractor.AndroidAbiPreference);

        Assert.That(File.ReadAllBytes(extracted.PathToAssembly), Is.EqualTo(BinarySentinel));
        Assert.That(File.ReadAllBytes(extracted.PathToMetadata), Is.EqualTo(MetadataSentinel));
        Assert.That(extracted.UnityVersion.Major, Is.EqualTo(6000));
        Assert.That(extracted.UnityVersion.Minor, Is.EqualTo(0));
        Assert.That(extracted.UnityVersion.Build, Is.EqualTo(23));
    }

    [Test]
    public void ExtractDispatchesOnFileNameHint()
    {
        using var apk = CreateZip(
            ("lib/arm64-v8a/libil2cpp.so", BinarySentinel),
            ("assets/bin/Data/Managed/Metadata/global-metadata.dat", MetadataSentinel),
            ("assets/bin/Data/globalgamemanagers", GlobalGameManagersBytes("2022.3.35f1"))
        );

        var extracted = ApkGameExtractor.Extract(apk, _outputDir, "game.apk");

        Assert.That(File.ReadAllBytes(extracted.PathToAssembly), Is.EqualTo(BinarySentinel));
    }

    [Test]
    public void MultipleApksExtractBinaryAndMetadataFromDifferentApks()
    {
        //Installed split apps: metadata + version in the base APK, libil2cpp.so only in the config split.
        using var baseApk = CreateZip(
            ("assets/bin/Data/Managed/Metadata/global-metadata.dat", MetadataSentinel),
            ("assets/bin/Data/globalgamemanagers", GlobalGameManagersBytes("2022.3.35f1"))
        );
        using var configSplit = CreateZip(
            ("lib/arm64-v8a/libil2cpp.so", BinarySentinel)
        );

        var extracted = ApkGameExtractor.ExtractFromMultipleApks(
            new Stream[] { baseApk, configSplit },
            _outputDir,
            ApkGameExtractor.AndroidAbiPreference);

        Assert.That(File.ReadAllBytes(extracted.PathToAssembly), Is.EqualTo(BinarySentinel));
        Assert.That(File.ReadAllBytes(extracted.PathToMetadata), Is.EqualTo(MetadataSentinel));
        Assert.That(extracted.UnityVersion.Major, Is.EqualTo(2022));
    }

    [Test]
    public void MultipleApksPreferAbiAcrossArchivesOverEntryOrder()
    {
        //armeabi binary in the first APK must not win over the preferred arm64 one in the second.
        using var firstApk = CreateZip(
            ("lib/armeabi-v7a/libil2cpp.so", Encoding.UTF8.GetBytes("armv7-binary")),
            ("assets/bin/Data/Managed/Metadata/global-metadata.dat", MetadataSentinel),
            ("assets/bin/Data/globalgamemanagers", GlobalGameManagersBytes("2022.3.35f1"))
        );
        using var secondApk = CreateZip(
            ("lib/arm64-v8a/libil2cpp.so", BinarySentinel)
        );

        var extracted = ApkGameExtractor.ExtractFromMultipleApks(
            new Stream[] { firstApk, secondApk },
            _outputDir,
            ApkGameExtractor.AndroidAbiPreference);

        Assert.That(File.ReadAllBytes(extracted.PathToAssembly), Is.EqualTo(BinarySentinel));
    }

    private static byte[] GlobalGameManagersBytes(string unityVersion)
    {
        //LibCpp2IlMain.GetVersionFromGlobalGameManagers reads the null-terminated version
        //string starting at offset 0x14 of the file.
        var bytes = new byte[0x40];
        var versionBytes = Encoding.ASCII.GetBytes(unityVersion);
        versionBytes.CopyTo(bytes, 0x14);
        return bytes;
    }

    private static MemoryStream CreateZip(params (string EntryName, byte[] Contents)[] entries)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entryName, contents) in entries)
            {
                var entry = archive.CreateEntry(entryName);
                using var entryStream = entry.Open();
                entryStream.Write(contents, 0, contents.Length);
            }
        }

        stream.Position = 0;
        return stream;
    }
}
