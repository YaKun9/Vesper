using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Vesper;

internal static partial class MacPlatform
{
    private const string ObjCLibrary = "/usr/lib/libobjc.A.dylib";
    private const nint NSWindowToolbarStyleUnifiedCompact = 4;
    private static readonly Uri _iconUri = new("avares://Vesper/Assets/vesper-app-icon.png");

    public static void ApplyDockIcon()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        byte[] iconBytes;
        using (var stream = AssetLoader.Open(_iconUri))
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            iconBytes = buffer.ToArray();
        }

        var nsAppClass = ObjCGetClass("NSApplication");
        var nsDataClass = ObjCGetClass("NSData");
        var nsImageClass = ObjCGetClass("NSImage");
        if (nsAppClass == 0 || nsDataClass == 0 || nsImageClass == 0)
        {
            return;
        }

        var nsApp = ObjCMsgSend(nsAppClass, SelRegisterName("sharedApplication"));
        if (nsApp == 0)
        {
            return;
        }

        nint nsData;
        var pinned = GCHandle.Alloc(iconBytes, GCHandleType.Pinned);
        try
        {
            nsData = ObjCMsgSend(
                nsDataClass,
                SelRegisterName("dataWithBytes:length:"),
                pinned.AddrOfPinnedObject(),
                (nuint)iconBytes.Length);
        }
        finally
        {
            pinned.Free();
        }

        if (nsData == 0)
        {
            return;
        }

        var imageAlloc = ObjCMsgSend(nsImageClass, SelRegisterName("alloc"));
        if (imageAlloc == 0)
        {
            return;
        }

        var nsImage = ObjCMsgSend(imageAlloc, SelRegisterName("initWithData:"), nsData);
        if (nsImage == 0)
        {
            return;
        }

        try
        {
            _ = ObjCMsgSend(nsApp, SelRegisterName("setApplicationIconImage:"), nsImage);
        }
        finally
        {
            _ = ObjCMsgSend(nsImage, SelRegisterName("release"));
        }
    }

    public static void ApplyUnifiedTitleBar(Window window)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var handle = window.TryGetPlatformHandle();
        if (handle is not { Handle: not 0, HandleDescriptor: "NSWindow" })
        {
            return;
        }

        var nsStringClass = ObjCGetClass("NSString");
        var nsToolbarClass = ObjCGetClass("NSToolbar");
        if (nsStringClass == 0 || nsToolbarClass == 0)
        {
            return;
        }

        var identifier = ObjCMsgSendUtf8(nsStringClass, SelRegisterName("stringWithUTF8String:"), "VesperTitleBar");
        if (identifier == 0)
        {
            return;
        }

        var toolbarAlloc = ObjCMsgSend(nsToolbarClass, SelRegisterName("alloc"));
        if (toolbarAlloc == 0)
        {
            return;
        }

        var toolbar = ObjCMsgSend(toolbarAlloc, SelRegisterName("initWithIdentifier:"), identifier);
        if (toolbar == 0)
        {
            return;
        }

        try
        {
            _ = ObjCMsgSend(toolbar, SelRegisterName("setShowsBaselineSeparator:"), 0);
            _ = ObjCMsgSend(handle.Handle, SelRegisterName("setToolbar:"), toolbar);
            _ = ObjCMsgSend(handle.Handle, SelRegisterName("setToolbarStyle:"), NSWindowToolbarStyleUnifiedCompact);
        }
        finally
        {
            _ = ObjCMsgSend(toolbar, SelRegisterName("release"));
        }
    }

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjCGetClass(string name);

    [LibraryImport(ObjCLibrary, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SelRegisterName(string name);

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static partial nint ObjCMsgSend(nint receiver, nint selector);

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static partial nint ObjCMsgSend(nint receiver, nint selector, nint arg1);

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static partial nint ObjCMsgSend(nint receiver, nint selector, nint arg1, nuint arg2);

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjCMsgSendUtf8(nint receiver, nint selector, string arg1);
}
