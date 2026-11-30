using System.Runtime.InteropServices;
using TextEncoding = System.Text.Encoding;

namespace VRThumbnailMaker.Media.Rendering;

internal static unsafe class HlslCompiler
{
    public static byte[] Compile(string source, string entryPoint, string target)
    {
        var bytes = TextEncoding.UTF8.GetBytes(source);
        nint code;
        nint errors;
        fixed (byte* pointer = bytes)
        {
            var result = D3DCompile(pointer, (nuint)bytes.Length, "VrProjection.hlsl", 0, 0, entryPoint,
                target, 1u << 15, 0, out code, out errors);
            try
            {
                if (result < 0)
                    throw new InvalidOperationException(errors != 0 ? TextEncoding.UTF8.GetString(Data(errors)).TrimEnd('\0') : $"D3DCompile failed: 0x{result:X8}");
                return Data(code);
            }
            finally
            {
                if (code != 0) Marshal.Release(code);
                if (errors != 0) Marshal.Release(errors);
            }
        }
    }

    private static byte[] Data(nint blob)
    {
        var methods = *(nint**)blob;
        var getPointer = (delegate* unmanaged[Stdcall]<nint, void*>)methods[3];
        var getLength = (delegate* unmanaged[Stdcall]<nint, nuint>)methods[4];
        return new ReadOnlySpan<byte>(getPointer(blob), checked((int)getLength(blob))).ToArray();
    }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte* source, nuint length, string name, nint defines, nint include,
        string entryPoint, string target, uint flags, uint secondaryFlags, out nint code, out nint errors);
}
