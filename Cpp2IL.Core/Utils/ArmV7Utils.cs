using System;
using System.Collections.Generic;
using System.Linq;
using Gee.External.Capstone;
using Gee.External.Capstone.Arm;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Utils;

public static class ArmV7Utils
{
    private static CapstoneArmDisassembler? _armDisassembler;
    private static string? _capstoneInitError;

    private static void InitArmDecompilation()
    {
        try
        {
            var disassembler = CapstoneDisassembler.CreateArmDisassembler(ArmDisassembleMode.Arm);
            disassembler.EnableInstructionDetails = true;
            disassembler.EnableSkipDataMode = true;
            disassembler.DisassembleSyntax = DisassembleSyntax.Intel;
            _armDisassembler = disassembler;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            //The Capstone binding needs a native library for the host platform. Desktop builds
            //ship one, but e.g. the Android build does not (and Android app processes cannot
            //load arbitrary loose native libraries anyway). Remember the failure so callers get
            //an actionable message instead of a raw DllNotFoundException, and so we do not retry
            //(and re-fail) on every method.
            _capstoneInitError = e.Message;
        }
    }

    private static CapstoneArmDisassembler GetDisassembler()
    {
        if (_armDisassembler == null && _capstoneInitError == null)
            InitArmDecompilation();

        if (_armDisassembler != null)
            return _armDisassembler;

        throw new NotSupportedException(
            "ARMv7 disassembly is not available on this platform: the native Capstone library could not be loaded " +
            $"({_capstoneInitError}). Metadata-only output (such as the dummydll/dll_default formats) still works for " +
            "armeabi-v7a games; for full method-body recovery, re-run desktop Cpp2IL, or provide the arm64-v8a " +
            "libil2cpp.so from the APK instead.");
    }

    public static BinarySlice TryGetMethodBodyBytesFast(ApplicationAnalysisContext appContext, ulong virtAddress, bool isCAGen)
    {
        var binary = appContext.Binary;
        var startOfNext = appContext.GetAddressOfNextFunctionStart(virtAddress);

        var length = (startOfNext - virtAddress);
        if (isCAGen && length > 50_000)
            return BinarySlice.Empty;

        if (startOfNext <= 0)
            //We have to fall through to default behavior for the last method because we cannot accurately pinpoint its end
            return BinarySlice.Empty;

        var rawStartOfNextMethod = binary.MapVirtualAddressToRaw(startOfNext);

        var rawStart = binary.MapVirtualAddressToRaw(virtAddress);
        if (rawStartOfNextMethod < rawStart)
            rawStartOfNextMethod = binary.RawLength;

        return new BinarySlice(binary, (int)rawStart, (int)(rawStartOfNextMethod - rawStart));
    }

    public static List<ArmInstruction> GetArmV7MethodBodyAtVirtualAddress(ApplicationAnalysisContext appContext, ulong virtAddress, bool managed = true, int count = -1)
    {
        var binary = appContext.Binary;
        var disassembler = GetDisassembler();

        //We can't use CppMethodBodyBytes to get the byte array, because ARMv7 doesn't have filler bytes like x86 does.
        //So we can't work out the end of the method.
        //But we can find the start of the next one! (If managed)
        if (managed)
        {
            var startOfNext = appContext.GetAddressOfNextFunctionStart(virtAddress);

            //We have to fall through to default behavior for the last method because we cannot accurately pinpoint its end
            if (startOfNext > 0)
            {
                var rawStartOfNextMethod = binary.MapVirtualAddressToRaw(startOfNext);

                var rawStart = binary.MapVirtualAddressToRaw(virtAddress);
                if (rawStartOfNextMethod < rawStart)
                    rawStartOfNextMethod = binary.RawLength;

                var bytes = binary.GetRawBinaryContent()[(int)rawStart..(int)rawStartOfNextMethod];

                var iter = disassembler.Iterate(bytes.ToArray(), (long)virtAddress);
                if (count > 0)
                    iter = iter.Take(count);

                return iter.ToList();
            }
        }

        //Unmanaged function, look for first b or bl
        var pos = (int)binary.MapVirtualAddressToRaw(virtAddress);
        var allBytes = binary.GetRawBinaryContent();
        List<ArmInstruction> ret = [];

        while (!ret.Any(i => i.Mnemonic is "b" or ".byte") && (count == -1 || ret.Count < count))
        {
            //All arm64 instructions are 4 bytes
            ret.AddRange(disassembler.Iterate(allBytes[pos..(pos + 4)].ToArray(), (long)virtAddress));
            virtAddress += 4;
            pos += 4;
        }

        return ret;
    }
}
