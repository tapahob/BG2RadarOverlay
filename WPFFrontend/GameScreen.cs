using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using BGOverlay;
using static WinApiBindings.WinAPIBindings;

namespace WPFFrontend;

internal sealed class GameScreen
{
    private readonly IntPtr chitinGlobal;

    internal GameScreen(Process process)
    {
        try
        {
            var module = process.MainModule;
            using var file = File.OpenRead(module.FileName);
            using var image = new PEReader(file);
            var code = image.PEHeaders.SectionHeaders.First(s => s.Name == ".text");
            var bytes = image.GetSectionData(code.VirtualAddress).GetContent().AsSpan();

            // EEex's InfinityLoader.db locates g_pBaldurChitin from this instruction
            // sequence. Resolve the RIP-relative load once for this game build.
            ReadOnlySpan<byte> signature = [0x48, 0x89, 0x5C, 0x24, 0x30, 0x48, 0x8B, 0x5E, 0x10];
            int match = bytes.IndexOf(signature);
            const int displacement = 30;
            if (match < 0 || match + displacement + 4 > bytes.Length ||
                bytes[(match + signature.Length)..].IndexOf(signature) >= 0 ||
                !bytes.Slice(match + displacement - 3, 3).SequenceEqual(new byte[] { 0x48, 0x8B, 0x05 }))
                throw new InvalidDataException("Unrecognized g_pBaldurChitin reference.");

            int rva = code.VirtualAddress + match + displacement + 4 + BitConverter.ToInt32(bytes[(match + displacement)..]);
            if (rva >= 0 && rva <= module.ModuleMemorySize - IntPtr.Size)
                chitinGlobal = module.BaseAddress + rva;
        }
        catch (Exception ex)
        {
            Logger.Error("Could not locate the active game screen for casting labels", ex);
        }
    }

    internal bool IsWorldActive()
    {
        if (chitinGlobal == IntPtr.Zero) return false;
        var chitin = ReadPointer(chitinGlobal);
        if (chitin == IntPtr.Zero) return false;
        var world = ReadPointer(chitin + 0x1110); // CBaldurChitin::m_pEngineWorld
        return world != IntPtr.Zero && ReadPointer(chitin + 0x208) == world; // CChitin::pActiveEngine
    }
}
