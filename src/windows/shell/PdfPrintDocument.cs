using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// PDFium's Windows EMF backend emits printer drawing commands for supported
// objects and handles image masks itself. Office supplies a live PDF snapshot.
internal sealed class PdfPrintDocument : PrintDocument {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("pdfium.dll")] static extern void FPDF_InitLibrary();
    [DllImport("pdfium.dll")] static extern int FPDF_SetPrintMode(int mode);
    [DllImport("pdfium.dll")] static extern IntPtr FPDF_LoadDocument(byte[] path, IntPtr password);
    [DllImport("pdfium.dll")] static extern void FPDF_CloseDocument(IntPtr doc);
    [DllImport("pdfium.dll")] static extern int FPDF_GetPageCount(IntPtr doc);
    [DllImport("pdfium.dll")] static extern int FPDF_GetPageSizeByIndex(IntPtr doc, int index, out double width, out double height);
    [DllImport("pdfium.dll")] static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);
    [DllImport("pdfium.dll")] static extern void FPDF_ClosePage(IntPtr page);
    [DllImport("pdfium.dll")] static extern int FPDF_RenderPage(IntPtr dc, IntPtr page, int x, int y, int w, int h, int rotation, int flags);
    [DllImport("pdfium.dll")] static extern IntPtr FPDFBitmap_CreateEx(int width,int height,int format,IntPtr buffer,int stride);
    [DllImport("pdfium.dll")] static extern void FPDFBitmap_FillRect(IntPtr bitmap,int left,int top,int width,int height,uint color);
    [DllImport("pdfium.dll")] static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport("pdfium.dll")] static extern void FPDF_RenderPageBitmap(IntPtr bitmap,IntPtr page,int x,int y,int width,int height,int rotation,int flags);
    static readonly Lazy<bool> initialized = new Lazy<bool>(delegate {
        EditorBridge.CheckIntegrity();
        string dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "controller", "pypdfium2_raw", "pdfium.dll");
        if (LoadLibraryEx(dll, IntPtr.Zero, 0x100 | 0x800) == IntPtr.Zero) throw new IOException("PrintLibrary");
        FPDF_InitLibrary();
        return FPDF_SetPrintMode(6) != 0; // FPDF_PRINTMODE_EMF_IMAGE_MASKS
    });
    IntPtr pdf;
    readonly int pages;
    internal int PageCount { get { return pages; } }
    int index, last;
    SizeF source;
    // Zero-based page shown by the caller, used for the Current page choice.
    internal int CurrentPage = -1;

    // Resolve the Windows print range into zero-based inclusive pages.
    // Returns false when the requested pages are outside this document.
    internal static bool TryResolveRange(PrinterSettings settings, int pageCount, int currentPage, out int first, out int final) {
        first = 0; final = pageCount - 1;
        if (pageCount < 1) return false;
        if (settings.PrintRange == PrintRange.SomePages) {
            first = settings.FromPage - 1; final = settings.ToPage - 1;
        } else if (settings.PrintRange == PrintRange.CurrentPage) {
            first = final = currentPage;
        }
        return first >= 0 && final >= first && final < pageCount;
    }

    internal PdfPrintDocument(string path, string title) {
        if (!initialized.Value) throw new IOException("PrintMode");
        DocumentName = title;
        pdf = FPDF_LoadDocument(Encoding.UTF8.GetBytes(path + "\0"), IntPtr.Zero);
        if (pdf == IntPtr.Zero) throw new IOException("PrintInput");
        pages = FPDF_GetPageCount(pdf);
        if (pages < 1) { Dispose(); throw new IOException("PrintPages"); }
    }
    internal Bitmap RenderPreview(int pageIndex) {
        const int maxEdge=1536, bgrx=3;
        double width,height;
        if(FPDF_GetPageSizeByIndex(pdf,pageIndex,out width,out height)==0 ||
            !(width>0 && height>0) || width>14400 || height>14400)
            throw new IOException("PrintPageSize");
        double scale=Math.Min(2, maxEdge/Math.Max(width,height));
        int pixelsWide=Math.Max(1,(int)Math.Round(width*scale));
        int pixelsHigh=Math.Max(1,(int)Math.Round(height*scale));
        var image=new Bitmap(pixelsWide,pixelsHigh,PixelFormat.Format32bppRgb);
        try {
            var bits=image.LockBits(new Rectangle(0,0,pixelsWide,pixelsHigh),ImageLockMode.WriteOnly,PixelFormat.Format32bppRgb);
            try {
                IntPtr bitmap=FPDFBitmap_CreateEx(pixelsWide,pixelsHigh,bgrx,bits.Scan0,bits.Stride);
                if(bitmap==IntPtr.Zero) throw new IOException("PrintRender");
                try {
                    IntPtr page=FPDF_LoadPage(pdf,pageIndex);
                    if(page==IntPtr.Zero) throw new IOException("PrintPage");
                    try {
                        FPDFBitmap_FillRect(bitmap,0,0,pixelsWide,pixelsHigh,0xffffffff);
                        FPDF_RenderPageBitmap(bitmap,page,0,0,pixelsWide,pixelsHigh,0,0x800 | 1);
                    } finally {FPDF_ClosePage(page);}
                } finally {FPDFBitmap_Destroy(bitmap);}
            } finally {image.UnlockBits(bits);}
            return image;
        } catch {
            image.Dispose();
            throw;
        }
    }

    protected override void OnBeginPrint(PrintEventArgs e) {
        if (!TryResolveRange(PrinterSettings, pages, CurrentPage, out index, out last)) throw new IOException("PrintRange");
        base.OnBeginPrint(e);
    }
    protected override void OnQueryPageSettings(QueryPageSettingsEventArgs e) {
        double width, height;
        if (FPDF_GetPageSizeByIndex(pdf,index,out width,out height) == 0 || !(width > 0 && height > 0) || width > 14400 || height > 14400)
            throw new IOException("PrintPageSize");
        source = new SizeF((float)(width / 72), (float)(height / 72));
        e.PageSettings.Landscape = width > height;
        double shortSide = Math.Min(width, height) * 100 / 72, longSide = Math.Max(width, height) * 100 / 72;
        foreach (PaperSize paper in PrinterSettings.PaperSizes)
            if (Math.Abs(paper.Width - shortSide) < 2 && Math.Abs(paper.Height - longSide) < 2) { e.PageSettings.PaperSize = paper; break; }
        base.OnQueryPageSettings(e);
    }
    protected override void OnPrintPage(PrintPageEventArgs e) {
        // Map PDF media to physical paper. On matching paper keep the actual
        // size; hardware margins clip only regions the printer cannot reach.
        var paper = e.PageBounds;
        double scale = Math.Min(1, Math.Min(paper.Width / (100.0 * source.Width), paper.Height / (100.0 * source.Height)));
        float dpiX = e.Graphics.DpiX, dpiY = e.Graphics.DpiY;
        int width = Math.Max(1,(int)Math.Round(source.Width * scale * dpiX));
        int height = Math.Max(1,(int)Math.Round(source.Height * scale * dpiY));
        bool preview = PrintController.IsPreview;
        double left = (paper.Width / 100.0 - source.Width * scale) / 2 - (preview ? 0 : e.PageSettings.HardMarginX / 100.0);
        double top = (paper.Height / 100.0 - source.Height * scale) / 2 - (preview ? 0 : e.PageSettings.HardMarginY / 100.0);
        var page = FPDF_LoadPage(pdf, index);
        if (page == IntPtr.Zero) throw new IOException("PrintPage");
        try {
            var dc = e.Graphics.GetHdc();
            try {
                if (FPDF_RenderPage(dc,page,(int)Math.Round(left*dpiX),(int)Math.Round(top*dpiY),width,height,0,0x800 | 1) == 0)
                    throw new IOException("PrintRender");
            } finally { e.Graphics.ReleaseHdc(dc); }
        } finally { FPDF_ClosePage(page); }
        e.HasMorePages = ++index <= last;
        base.OnPrintPage(e);
    }
    protected override void Dispose(bool disposing) {
        if (pdf != IntPtr.Zero) { FPDF_CloseDocument(pdf); pdf = IntPtr.Zero; }
        base.Dispose(disposing);
    }
}
