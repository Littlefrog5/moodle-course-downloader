[CmdletBinding()]
param([Parameter(Mandatory)][string[]]$Images)

$ErrorActionPreference = 'Stop'
# Read the first RT_GROUP_ICON and its RT_ICON resources as data, never execute the image.
if (!('MoodlyIconCheck' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Runtime.InteropServices;
public static class MoodlyIconCheck {
    delegate bool Visit(IntPtr module, IntPtr type, IntPtr name, IntPtr param);
    [DllImport("kernel32", CharSet=CharSet.Unicode)] static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32")] static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32")] static extern bool EnumResourceNamesW(IntPtr module, IntPtr type, Visit visit, IntPtr param);
    [DllImport("kernel32")] static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32")] static extern int SizeofResource(IntPtr module, IntPtr info);
    [DllImport("kernel32")] static extern IntPtr LoadResource(IntPtr module, IntPtr info);
    [DllImport("kernel32")] static extern IntPtr LockResource(IntPtr data);
    static byte[] Read(IntPtr module, IntPtr type, IntPtr name) {
        IntPtr info = FindResourceW(module, name, type);
        if (info == IntPtr.Zero) throw new InvalidDataException("Missing icon resource");
        var bytes = new byte[SizeofResource(module, info)];
        Marshal.Copy(LockResource(LoadResource(module, info)), bytes, 0, bytes.Length);
        return bytes;
    }
    public static void Verify(string file, byte[] ico) {
        IntPtr module = LoadLibraryEx(file, IntPtr.Zero, 0x22);
        if (module == IntPtr.Zero) throw new IOException(file);
        try {
            byte[] group = null;
            EnumResourceNamesW(module, (IntPtr)14, (m, t, n, p) => { group = Read(m, t, n); return false; }, IntPtr.Zero);
            int[] sizes = {16,24,32,48,64,128,256};
            if (group == null || BitConverter.ToUInt16(group,4) != sizes.Length || BitConverter.ToUInt16(ico,4) != sizes.Length)
                throw new InvalidDataException("Expected seven icon sizes: " + file);
            for (int i=0; i<sizes.Length; i++) {
                int src = 6+i*16, j = 0;
                while (j < sizes.Length && group[6+j*14] != ico[src]) j++;
                if (ico[src] != sizes[i]%256 || ico[src+1] != ico[src] || j == sizes.Length || group[7+j*14] != ico[src])
                    throw new InvalidDataException("Missing icon size " + sizes[i]);
                byte[] frame = Read(module, (IntPtr)3, (IntPtr)BitConverter.ToUInt16(group,18+j*14));
                int start = BitConverter.ToInt32(ico,src+12), length = BitConverter.ToInt32(ico,src+8);
                if (!ico.AsSpan(start,length).SequenceEqual(frame)) throw new InvalidDataException(file+": wrong frame at "+sizes[i]);
            }
        } finally { FreeLibrary(module); }
    }
}
"@
}
$icon = [IO.File]::ReadAllBytes("$PSScriptRoot/../src/MoodleCourseDownloader/Assets/Moodly.ico")
foreach ($image in $Images) {
    [MoodlyIconCheck]::Verify((Resolve-Path -LiteralPath $image).Path, $icon)
    "PASS Moodly icon: 7/7 frames match in $([IO.Path]::GetFileName($image))"
}
