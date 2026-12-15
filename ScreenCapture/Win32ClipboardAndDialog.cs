using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LegionCtl.ScreenCapture;

internal static class Win32ClipboardAndDialog
{
    private const uint CF_DIB = 8;
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;
    private static readonly IntPtr HwndMessage = new(-3);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAMEW
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public string lpstrFilter;
        public string? lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public string? lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public string? lpstrTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int flagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetSaveFileNameW(ref OPENFILENAMEW ofn);

    private static IntPtr AllocGlobalBytes(byte[] data)
    {
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (nuint)data.Length);
        if (hGlobal == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return IntPtr.Zero;
        }

        try
        {
            Marshal.Copy(data, 0, ptr, data.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
        return hGlobal;
    }

    // EmptyClipboard() requires a non-NULL owner HWND passed to OpenClipboard(hwnd),
    // otherwise EmptyClipboard sets clipboard owner to NULL and causes SetClipboardData to fail!
    private static void WithValidClipboardOwner(Action putClipboardAction)
    {
        IntPtr ownerHwnd = CreateWindowExW(0, "STATIC", "LegionCtlClipOwner", 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        try
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (OpenClipboard(ownerHwnd))
                {
                    try
                    {
                        EmptyClipboard();
                        putClipboardAction();
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                    return;
                }
                Thread.Sleep(15);
            }
        }
        finally
        {
            if (ownerHwnd != IntPtr.Zero)
                DestroyWindow(ownerHwnd);
        }
    }

    public static void SetClipboardBitmap(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int stride = w * 4;

        // 1. Build standard bottom-up 32bpp CF_DIB (universal across all Windows apps & Win+V history)
        byte[] dib = new byte[40 + stride * h];
        BitConverter.GetBytes(40).CopyTo(dib, 0);          // biSize
        BitConverter.GetBytes(w).CopyTo(dib, 4);           // biWidth
        BitConverter.GetBytes(h).CopyTo(dib, 8);           // biHeight (positive = bottom-up)
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);   // biPlanes
        BitConverter.GetBytes((short)32).CopyTo(dib, 14);  // biBitCount
        BitConverter.GetBytes(0).CopyTo(dib, 16);          // biCompression = BI_RGB
        BitConverter.GetBytes(stride * h).CopyTo(dib, 20); // biSizeImage

        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(bd.Scan0 + (h - 1 - y) * bd.Stride, dib, 40 + y * stride, stride);
            }
        }
        finally
        {
            bmp.UnlockBits(bd);
        }

        // 2. Also encode lossless PNG stream for Chromium/Electron/modern apps
        byte[] pngBytes;
        using (var ms = new MemoryStream())
        {
            bmp.Save(ms, ImageFormat.Png);
            pngBytes = ms.ToArray();
        }

        uint cfPng = RegisterClipboardFormatW("PNG");

        WithValidClipboardOwner(() =>
        {
            IntPtr hDib = AllocGlobalBytes(dib);
            if (hDib != IntPtr.Zero && SetClipboardData(CF_DIB, hDib) == IntPtr.Zero)
                GlobalFree(hDib);

            if (cfPng != 0)
            {
                IntPtr hPng = AllocGlobalBytes(pngBytes);
                if (hPng != IntPtr.Zero && SetClipboardData(cfPng, hPng) == IntPtr.Zero)
                    GlobalFree(hPng);
            }
        });
    }

    public static void SetClipboardText(string text)
    {
        byte[] bytes = System.Text.Encoding.Unicode.GetBytes(text + "\0");
        WithValidClipboardOwner(() =>
        {
            IntPtr hText = AllocGlobalBytes(bytes);
            if (hText != IntPtr.Zero && SetClipboardData(CF_UNICODETEXT, hText) == IntPtr.Zero)
                GlobalFree(hText);
        });
    }

    public static string? ShowSavePngDialog(IntPtr ownerHwnd, string defaultFileName)
    {
        const int maxChars = 1024;
        IntPtr fileBuf = Marshal.AllocHGlobal(maxChars * 2);
        try
        {
            unsafe
            {
                new Span<byte>((void*)fileBuf, maxChars * 2).Clear();
            }
            char[] initChars = defaultFileName.ToCharArray();
            Marshal.Copy(initChars, 0, fileBuf, Math.Min(initChars.Length, maxChars - 2));

            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = "PNG Image (*.png)\0*.png\0All Files (*.*)\0*.*\0",
                nFilterIndex = 1,
                lpstrFile = fileBuf,
                nMaxFile = maxChars,
                lpstrInitialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                lpstrTitle = "Save Screenshot",
                lpstrDefExt = "png",
                Flags = 0x00000002 | 0x00000800 | 0x00080000
            };

            if (GetSaveFileNameW(ref ofn))
            {
                return Marshal.PtrToStringUni(fileBuf);
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(fileBuf);
        }
    }

    public static WriteableBitmap BitmapToWriteableBitmap(Bitmap bmp)
    {
        var wb = new WriteableBitmap(bmp.Width, bmp.Height);
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int byteLen = bmp.Width * bmp.Height * 4;
            byte[] pixels = new byte[byteLen];
            if (data.Stride == bmp.Width * 4)
            {
                Marshal.Copy(data.Scan0, pixels, 0, byteLen);
            }
            else
            {
                for (int y = 0; y < bmp.Height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * bmp.Width * 4, bmp.Width * 4);
                }
            }

            using var stream = wb.PixelBuffer.AsStream();
            stream.Write(pixels, 0, byteLen);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        wb.Invalidate();
        return wb;
    }
}
