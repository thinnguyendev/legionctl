using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LegionCtl.ScreenCapture;

internal static class Win32ClipboardAndDialog
{
    private const uint CF_BITMAP = 2;
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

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

    public static void SetClipboardBitmap(Bitmap bmp)
    {
        IntPtr hBitmap = bmp.GetHbitmap();
        bool transferred = false;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    EmptyClipboard();
                    if (SetClipboardData(CF_BITMAP, hBitmap) != IntPtr.Zero)
                    {
                        transferred = true;
                    }
                }
                finally
                {
                    CloseClipboard();
                }
                break;
            }
            Thread.Sleep(15);
        }

        if (!transferred && hBitmap != IntPtr.Zero)
        {
            DeleteObject(hBitmap);
        }
    }

    public static void SetClipboardText(string text)
    {
        byte[] bytes = System.Text.Encoding.Unicode.GetBytes(text + "\0");
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
        if (hGlobal == IntPtr.Zero) return;

        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr != IntPtr.Zero)
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            GlobalUnlock(hGlobal);
        }

        if (OpenClipboard(IntPtr.Zero))
        {
            try
            {
                EmptyClipboard();
                SetClipboardData(CF_UNICODETEXT, hGlobal);
            }
            finally
            {
                CloseClipboard();
            }
        }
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
                lpstrTitle = "Lưu ảnh chụp màn hình",
                lpstrDefExt = "png",
                Flags = 0x00000002 | 0x00000800 | 0x00080000 // OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST | OFN_EXPLORER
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
