using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace TauSharp.Desktop.Hosting;

/// <summary>A PDF document that is drawn page by page with PDFium.</summary>
public sealed unsafe partial class PdfDocument : IDisposable
{
    // PDFium must not be called on two threads at once, also not for different documents.
    private static readonly Lock Gate = new();
    private static bool _isReady;
    // PDFium reads from this memory for as long as the document is open.
    private void* _data;
    private nint _document;

    /// <summary>Page sizes in points, 72 to the inch.</summary>
    public IReadOnlyList<Size> Pages { get; }

    public PdfDocument(byte[] data)
    {
        lock (Gate)
        {
            if (!_isReady) { FPDF_InitLibrary(); _isReady = true; }
            _data = NativeMemory.Alloc((nuint)Math.Max(1, data.Length));
            data.CopyTo(new Span<byte>(_data, data.Length));
            _document = FPDF_LoadMemDocument64(_data, (nuint)data.Length, null);
            if (_document == 0)
            {
                var error = FPDF_GetLastError().Value;
                Free();
                throw new InvalidDataException(error == 4 ? "This PDF is protected with a password." : "This file is damaged or is not a PDF.");
            }
            var pages = new List<Size>();
            for (var i = 0; i < FPDF_GetPageCount(_document); i++)
                pages.Add(FPDF_GetPageSizeByIndexF(_document, i, out var size) != 0 && size is { Width: > 0, Height: > 0 } ? new(size.Width, size.Height) : new(612, 792));
            Pages = pages;
        }
    }

    /// <summary>Draws a page with the given width in pixels. Returns null once the document is closed.</summary>
    public WriteableBitmap? Draw(int index, int width)
    {
        var size = Pages[index];
        var height = Math.Max(1, (int)Math.Round(width * size.Height / size.Width));
        lock (Gate)
        {
            if (_document == 0) return null;
            var page = FPDF_LoadPage(_document, index);
            if (page == 0) return null;
            try
            {
                var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                using var frame = bitmap.Lock();
                var target = FPDFBitmap_CreateEx(width, height, Bgrx, (void*)frame.Address, frame.RowBytes);
                FPDFBitmap_FillRect(target, 0, 0, width, height, new(0xFFFFFFFF));
                FPDF_RenderPageBitmap(target, page, 0, 0, width, height, 0, WithAnnotations);
                FPDFBitmap_Destroy(target);
                return bitmap;
            }
            finally { FPDF_ClosePage(page); }
        }
    }

    public void Dispose() { lock (Gate) Free(); }

    private void Free()
    {
        if (_document != 0) FPDF_CloseDocument(_document);
        NativeMemory.Free(_data);
        _document = 0;
        _data = null;
    }

    private const int Bgrx = 3, WithAnnotations = 1;
    [StructLayout(LayoutKind.Sequential)] private struct SizeF { public float Width, Height; }
    private const string Lib = "pdfium";
    [LibraryImport(Lib)] private static partial void FPDF_InitLibrary();
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint FPDF_LoadMemDocument64(void* data, nuint size, string? password);
    // The C type is unsigned long, which has 32 bits on Windows and 64 elsewhere.
    [LibraryImport(Lib)] private static partial CULong FPDF_GetLastError();
    [LibraryImport(Lib)] private static partial int FPDF_GetPageCount(nint document);
    [LibraryImport(Lib)] private static partial int FPDF_GetPageSizeByIndexF(nint document, int index, out SizeF size);
    [LibraryImport(Lib)] private static partial nint FPDF_LoadPage(nint document, int index);
    [LibraryImport(Lib)] private static partial void FPDF_ClosePage(nint page);
    [LibraryImport(Lib)] private static partial void FPDF_CloseDocument(nint document);
    [LibraryImport(Lib)] private static partial nint FPDFBitmap_CreateEx(int width, int height, int format, void* data, int stride);
    [LibraryImport(Lib)] private static partial int FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, CULong color);
    [LibraryImport(Lib)] private static partial void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y, int width, int height, int rotate, int flags);
    [LibraryImport(Lib)] private static partial void FPDFBitmap_Destroy(nint bitmap);
}
