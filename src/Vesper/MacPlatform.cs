using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace Vesper;

/// <summary>
/// macOS 平台原生 AppKit 互操作辅助类，通过 <c>libobjc.A.dylib</c> 的 <c>LibraryImport</c> 源生成调用
/// Objective-C 运行时，在不引入完整 Cocoa 绑定且兼容 Native AOT 的前提下定制 Dock 图标与统一标题栏。
/// </summary>
/// <remarks>
/// <para>所有公开入口均内置 <see cref="OperatingSystem.IsMacOS"/> 守卫，在非 macOS 平台上安全空返回。</para>
/// <para>
/// 内存管理遵循 Objective-C 手动引用计数（MRC）规则：仅对通过 <c>alloc</c>/<c>init</c> 显式取得所有权的对象调用
/// <c>release</c>；<c>dataWithBytes:length:</c>、<c>stringWithUTF8String:</c> 等类工厂方法返回的均为自动释放对象，
/// 不可手动释放。
/// </para>
/// </remarks>
internal static partial class MacPlatform
{
    private const string ObjCLibrary = "/usr/lib/libobjc.A.dylib";
    private const nint NSWindowToolbarStyleUnifiedCompact = 4;
    private static readonly Uri _iconUri = new("avares://Vesper/Assets/vesper-app-icon.png");

    /// <summary>
    /// 仅在主程序包没有声明图标时，将内嵌 PNG 设为 macOS Dock 图标。
    /// 需在桌面端启动（<see cref="App.OnFrameworkInitializationCompleted"/>）且 <c>NSApplication</c> 就绪后调用；
    /// 直接通过 <c>dotnet run</c> 或未打包 <c>.app</c> Bundle 启动时，系统默认仅显示通用宿主图标。
    /// </summary>
    public static void ApplyDockIcon()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // 正式 .app 已由系统按尺寸选择 ICNS 图标。仅对未打包的程序设置内嵌 PNG。
        var bundle = ObjCMsgSend(ObjCGetClass("NSBundle"), SelRegisterName("mainBundle"));
        var key = ObjCMsgSendUtf8(ObjCGetClass("NSString"), SelRegisterName("stringWithUTF8String:"), "CFBundleIconFile");
        if (ObjCMsgSend(bundle, SelRegisterName("objectForInfoDictionaryKey:"), key) != 0)
        {
            return;
        }

        byte[] iconBytes;
        using (var stream = AssetLoader.Open(_iconUri))
        {
            iconBytes = new byte[stream.Length];
            stream.ReadExactly(iconBytes);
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
        // NSData 会同步复制字节，只需在原生调用期间固定托管数组。
        var pinned = GCHandle.Alloc(iconBytes, GCHandleType.Pinned);
        try
        {
            nsData = ObjCMsgSend(nsDataClass, SelRegisterName("dataWithBytes:length:"), pinned.AddrOfPinnedObject(), (nuint)iconBytes.Length);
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
            // 1024 像素对应 512 点的双倍图。按 1024 点交给 Retina 会再放大到 2048 像素。
            SetSize(nsImage, SelRegisterName("setSize:"), new NSSize(512, 512));
            _ = ObjCMsgSend(nsApp, SelRegisterName("setApplicationIconImage:"), nsImage);
        }
        finally
        {
            // alloc/init 取得的引用由本方法释放；工厂方法返回的 NSData 不归本方法所有。
            _ = ObjCMsgSend(nsImage, SelRegisterName("release"));
        }
    }

    /// <summary>
    /// 为窗口挂接无底部分隔线的紧凑统一标题栏（<c>NSWindowToolbarStyleUnifiedCompact</c>），使自绘标题栏与系统交通灯按钮融合。
    /// 必须在 <see cref="Window.Opened"/> 之后调用：窗口构造阶段原生 <c>NSWindow</c> 句柄尚未创建，无法安全发送消息。
    /// </summary>
    public static void ApplyUnifiedTitleBar(Window window)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // 这里只能向 NSWindow 发送窗口消息，不能把其他平台句柄当作 Objective-C 对象。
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
            // 先挂载原生工具栏，再由 AppKit 将它与标题栏合并。
            _ = ObjCMsgSend(toolbar, SelRegisterName("setShowsBaselineSeparator:"), 0);
            _ = ObjCMsgSend(handle.Handle, SelRegisterName("setToolbar:"), toolbar);
            _ = ObjCMsgSend(handle.Handle, SelRegisterName("setToolbarStyle:"), NSWindowToolbarStyleUnifiedCompact);
        }
        finally
        {
            // 这里只释放 alloc/init 取得的引用，窗口上的工具栏由 AppKit 持有。
            _ = ObjCMsgSend(toolbar, SelRegisterName("release"));
        }
    }

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjCGetClass(string name);

    [LibraryImport(ObjCLibrary, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SelRegisterName(string name);

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static partial void SetSize(nint receiver, nint selector, NSSize size);

    // objc_msgSend 在 C 层面虽为可变参数入口，但 Apple Silicon（arm64）ABI 中可变参数走栈、固定参数走寄存器；
    // 若共用可变参数签名或签名不匹配会在 arm64 上直接崩溃，因此每种参数组合必须声明独立的固定签名重载。
    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static partial nint ObjCMsgSend(nint receiver, nint selector);

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static partial nint ObjCMsgSend(nint receiver, nint selector, nint arg1);

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend")]
    private static partial nint ObjCMsgSend(nint receiver, nint selector, nint arg1, nuint arg2);

    [LibraryImport(ObjCLibrary, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint ObjCMsgSendUtf8(nint receiver, nint selector, string arg1);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NSSize(double Width, double Height);
}
