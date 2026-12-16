using System.Runtime.InteropServices;
using System.Text;

namespace Plugins.NativeAotHost;

/// <summary>
/// A plugin published as a Native AOT shared library and called through its C exports.
/// Native AOT libraries cannot be unloaded, so the library handle is intentionally never freed.
/// </summary>
internal sealed unsafe class NativePlugin
{
    private readonly delegate* unmanaged<byte*, byte*, int, int> m_greet;

    private NativePlugin(string path, delegate* unmanaged<byte*, byte*, int, int> greet)
    {
        Path = path;
        m_greet = greet;
    }

    public string Path { get; }

    public static IReadOnlyList<NativePlugin> LoadAll(string directory)
    {
        var extension = OperatingSystem.IsWindows() ? ".dll" : OperatingSystem.IsMacOS() ? ".dylib" : ".so";
        var paths = Directory.EnumerateFiles(directory, "*" + extension).Order(StringComparer.Ordinal);
        return paths.Select(Load).ToList();
    }

    private static NativePlugin Load(string path)
    {
        var handle = NativeLibrary.Load(path);
        if (!NativeLibrary.TryGetExport(handle, "fg_plugin_greet", out var greet))
            throw new InvalidOperationException($"'{path}' does not export fg_plugin_greet.");
        return new NativePlugin(path, (delegate* unmanaged<byte*, byte*, int, int>)greet);
    }

    public string Greet(string audience)
    {
        var audienceBytes = Encoding.UTF8.GetBytes(audience + '\0');
        var buffer = new byte[256];
        while (true)
        {
            int written;
            fixed (byte* audiencePointer = audienceBytes)
            fixed (byte* bufferPointer = buffer)
            {
                written = m_greet(audiencePointer, bufferPointer, buffer.Length);
            }

            if (written < 0)
                throw new InvalidOperationException($"'{Path}' failed to produce a greeting.");
            if (written <= buffer.Length)
                return Encoding.UTF8.GetString(buffer, 0, written);
            buffer = new byte[written];
        }
    }
}
