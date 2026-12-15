using System;
using System.Runtime.InteropServices;
using System.Text;
using NativeAotPlugins.Contracts;
using NativeGreetingPlugin.Generated;

namespace NativeAotPlugins.NativeGreetingPlugin;

public static unsafe class Exports
{
    /// <summary>
    /// Writes the UTF-8 greeting for the null-terminated UTF-8 <paramref name="audience"/> into
    /// <paramref name="destination"/>. Returns the greeting's byte count (retry with a larger buffer
    /// if it exceeds <paramref name="destinationLength"/>), or -1 on failure.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "fg_plugin_greet")]
    public static int Greet(byte* audience, byte* destination, int destinationLength)
    {
        try
        {
            var context = new HostGreetingContext(Marshal.PtrToStringUTF8((nint)audience) ?? string.Empty);
            using var container = new DependencyInjectionContainer(context);
            var message = container.Resolve<IGreeting>().GetMessage();
            var byteCount = Encoding.UTF8.GetByteCount(message);
            if (byteCount <= destinationLength)
                Encoding.UTF8.GetBytes(message, new Span<byte>(destination, destinationLength));
            return byteCount;
        }
        catch
        {
            // Exceptions must not cross the native boundary.
            return -1;
        }
    }
}
