using System.Runtime.InteropServices;

namespace Clearleaf.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct FS_RECTF { public float left, top, right, bottom; }

[StructLayout(LayoutKind.Sequential)]
public struct FS_SIZEF { public float width, height; }

[StructLayout(LayoutKind.Sequential)]
public struct FS_POINTF { public float x, y; public FS_POINTF(float x, float y) { this.x = x; this.y = y; } }

[StructLayout(LayoutKind.Sequential)]
public struct FS_MATRIX { public float a, b, c, d, e, f; }

[StructLayout(LayoutKind.Sequential)]
public struct FS_QUADPOINTSF { public float x1, y1, x2, y2, x3, y3, x4, y4; }

[StructLayout(LayoutKind.Sequential)]
public struct FPDF_FILEWRITE
{
    public int version;
    public IntPtr WriteBlock;
}

[StructLayout(LayoutKind.Sequential)]
public struct FPDF_FORMFILLINFO
{
    public int version;
    public IntPtr Release;
    public IntPtr FFI_Invalidate;
    public IntPtr FFI_OutputSelectedRect;
    public IntPtr FFI_SetCursor;
    public IntPtr FFI_SetTimer;
    public IntPtr FFI_KillTimer;
    public IntPtr FFI_GetLocalTime;
    public IntPtr FFI_OnChange;
    public IntPtr FFI_GetPage;
    public IntPtr FFI_GetCurrentPage;
    public IntPtr FFI_GetRotation;
    public IntPtr FFI_ExecuteNamedAction;
    public IntPtr FFI_SetTextFieldFocus;
    public IntPtr FFI_DoURIAction;
    public IntPtr FFI_DoGoToAction;
    public IntPtr m_pJsPlatform;
    // version 2 (XFA) fields, left null
    public int xfa_disabled;
    public IntPtr FFI_DisplayCaret;
    public IntPtr FFI_GetCurrentPageIndex;
    public IntPtr FFI_SetCurrentPage;
    public IntPtr FFI_GotoURL;
    public IntPtr FFI_GetPageViewRect;
    public IntPtr FFI_PageEvent;
    public IntPtr FFI_PopupMenu;
    public IntPtr FFI_OpenFile;
    public IntPtr FFI_EmailTo;
    public IntPtr FFI_UploadTo;
    public IntPtr FFI_GetPlatform;
    public IntPtr FFI_GetLanguage;
    public IntPtr FFI_DownloadFromURL;
    public IntPtr FFI_PostRequestURL;
    public IntPtr FFI_PutRequestURL;
    public IntPtr FFI_OnFocusChange;
    public IntPtr FFI_DoURIActionWithKeyboardModifier;
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate int WriteBlockDelegate(IntPtr pThis, IntPtr data, nuint size);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void FfiInvalidateDelegate(IntPtr pThis, IntPtr page, double left, double top, double right, double bottom);

public static unsafe class Pdfium
{
    const string Lib = "pdfium";

    public const int FPDF_ANNOT = 0x01;
    public const int FPDF_LCD_TEXT = 0x02;
    public const int FPDF_NO_CATCH = 0x100;
    public const int FPDF_PRINTING = 0x800;
    public const int FPDFBitmap_BGRA = 4;
    public const int FPDF_NO_INCREMENTAL = 2;

    public const int ANNOT_TEXT = 1, ANNOT_LINE = 4, ANNOT_SQUARE = 5, ANNOT_CIRCLE = 6, ANNOT_HIGHLIGHT = 9,
        ANNOT_UNDERLINE = 10, ANNOT_SQUIGGLY = 11, ANNOT_STRIKEOUT = 12, ANNOT_STAMP = 13, ANNOT_INK = 15, ANNOT_POPUP = 16, ANNOT_WIDGET = 20;
    public const int COLORTYPE_Color = 0, COLORTYPE_InteriorColor = 1;
    public const int ANNOT_FLAG_PRINT = 4;
    public const int FPDF_FONT_TRUETYPE = 2;
    public const int FPDF_FILLMODE_NONE = 0, FPDF_FILLMODE_ALTERNATE = 1;

    [DllImport(Lib)] public static extern void FPDF_InitLibrary();
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadMemDocument64(IntPtr data, nuint size, [MarshalAs(UnmanagedType.LPStr)] string password);
    [DllImport(Lib)] public static extern IntPtr FPDF_CreateNewDocument();
    [DllImport(Lib)] public static extern uint FPDF_GetLastError();
    [DllImport(Lib)] public static extern void FPDF_CloseDocument(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetPageCount(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDF_GetFileVersion(IntPtr doc, out int version);
    [DllImport(Lib)] public static extern uint FPDF_GetMetaText(IntPtr doc, [MarshalAs(UnmanagedType.LPStr)] string tag, byte* buffer, uint buflen);
    [DllImport(Lib)] public static extern int FPDF_GetFormType(IntPtr doc);

    [DllImport(Lib)] public static extern int FPDF_GetPageSizeByIndexF(IntPtr doc, int index, out FS_SIZEF size);
    [DllImport(Lib)] public static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);
    [DllImport(Lib)] public static extern void FPDF_ClosePage(IntPtr page);
    [DllImport(Lib)] public static extern float FPDF_GetPageWidthF(IntPtr page);
    [DllImport(Lib)] public static extern float FPDF_GetPageHeightF(IntPtr page);
    [DllImport(Lib)] public static extern int FPDF_GetPageBoundingBox(IntPtr page, out FS_RECTF rect);
    [DllImport(Lib)] public static extern int FPDFPage_GetRotation(IntPtr page);
    [DllImport(Lib)] public static extern void FPDFPage_SetRotation(IntPtr page, int rotate);
    [DllImport(Lib)] public static extern void FPDFPage_SetCropBox(IntPtr page, float left, float bottom, float right, float top);

    [DllImport(Lib)] public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr firstScan, int stride);
    [DllImport(Lib)] public static extern int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [DllImport(Lib)] public static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport(Lib)] public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [DllImport(Lib)] public static extern void FPDF_RenderPageBitmapWithMatrix(IntPtr bitmap, IntPtr page, ref FS_MATRIX matrix, ref FS_RECTF clipping, int flags);

    // Text
    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadPage(IntPtr page);
    [DllImport(Lib)] public static extern void FPDFText_ClosePage(IntPtr textPage);
    [DllImport(Lib)] public static extern int FPDFText_CountChars(IntPtr textPage);
    [DllImport(Lib)] public static extern uint FPDFText_GetUnicode(IntPtr textPage, int index);
    [DllImport(Lib)] public static extern int FPDFText_GetCharBox(IntPtr textPage, int index, out double left, out double right, out double bottom, out double top);
    [DllImport(Lib)] public static extern int FPDFText_GetCharIndexAtPos(IntPtr textPage, double x, double y, double xTol, double yTol);
    [DllImport(Lib)] public static extern int FPDFText_GetText(IntPtr textPage, int start, int count, ushort* result);
    [DllImport(Lib)] public static extern int FPDFText_CountRects(IntPtr textPage, int start, int count);
    [DllImport(Lib)] public static extern int FPDFText_GetRect(IntPtr textPage, int index, out double left, out double top, out double right, out double bottom);
    [DllImport(Lib)] public static extern IntPtr FPDFText_FindStart(IntPtr textPage, [MarshalAs(UnmanagedType.LPWStr)] string findwhat, uint flags, int startIndex);
    [DllImport(Lib)] public static extern int FPDFText_FindNext(IntPtr handle);
    [DllImport(Lib)] public static extern int FPDFText_GetSchResultIndex(IntPtr handle);
    [DllImport(Lib)] public static extern int FPDFText_GetSchCount(IntPtr handle);
    [DllImport(Lib)] public static extern void FPDFText_FindClose(IntPtr handle);

    // Links, actions, bookmarks
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetLinkAtPoint(IntPtr page, double x, double y);
    [DllImport(Lib)] public static extern int FPDFLink_Enumerate(IntPtr page, ref int startPos, out IntPtr link);
    [DllImport(Lib)] public static extern int FPDFLink_GetAnnotRect(IntPtr link, out FS_RECTF rect);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetDest(IntPtr doc, IntPtr link);
    [DllImport(Lib)] public static extern IntPtr FPDFLink_GetAction(IntPtr link);
    [DllImport(Lib)] public static extern uint FPDFAction_GetType(IntPtr action);
    [DllImport(Lib)] public static extern IntPtr FPDFAction_GetDest(IntPtr doc, IntPtr action);
    [DllImport(Lib)] public static extern uint FPDFAction_GetURIPath(IntPtr doc, IntPtr action, byte* buffer, uint buflen);
    [DllImport(Lib)] public static extern int FPDFDest_GetDestPageIndex(IntPtr doc, IntPtr dest);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetFirstChild(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetNextSibling(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern uint FPDFBookmark_GetTitle(IntPtr bookmark, byte* buffer, uint buflen);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetDest(IntPtr doc, IntPtr bookmark);
    [DllImport(Lib)] public static extern IntPtr FPDFBookmark_GetAction(IntPtr bookmark);

    // Page organisation
    [DllImport(Lib)] public static extern IntPtr FPDFPage_New(IntPtr doc, int index, double width, double height);
    [DllImport(Lib)] public static extern void FPDFPage_Delete(IntPtr doc, int index);
    [DllImport(Lib)] public static extern int FPDF_MovePages(IntPtr doc, int* pageIndices, nuint length, int destIndex);
    [DllImport(Lib)] public static extern int FPDF_ImportPagesByIndex(IntPtr dest, IntPtr src, int* pageIndices, nuint length, int index);
    [DllImport(Lib)] public static extern int FPDF_SaveAsCopy(IntPtr doc, ref FPDF_FILEWRITE fileWrite, uint flags);

    // Page objects
    [DllImport(Lib)] public static extern int FPDFPage_GenerateContent(IntPtr page);
    [DllImport(Lib)] public static extern int FPDFPage_CountObjects(IntPtr page);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);
    [DllImport(Lib)] public static extern int FPDFPage_RemoveObject(IntPtr page, IntPtr obj);
    [DllImport(Lib)] public static extern void FPDFPage_InsertObject(IntPtr page, IntPtr obj);
    [DllImport(Lib)] public static extern void FPDFPageObj_Destroy(IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetType(IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFPageObj_GetBounds(IntPtr obj, out float left, out float bottom, out float right, out float top);
    [DllImport(Lib)] public static extern int FPDF_PageToDevice(IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, out int deviceX, out int deviceY);
    public const int FPDF_PAGEOBJ_IMAGE = 3;
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_NewImageObj(IntPtr doc);
    [DllImport(Lib)] public static extern int FPDFImageObj_SetBitmap(IntPtr* pages, int count, IntPtr imageObj, IntPtr bitmap);
    [DllImport(Lib)] public static extern int FPDFImageObj_SetMatrix(IntPtr imageObj, double a, double b, double c, double d, double e, double f);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_CreateNewRect(float x, float y, float w, float h);
    [DllImport(Lib)] public static extern int FPDFPageObj_SetFillColor(IntPtr obj, uint r, uint g, uint b, uint a);
    [DllImport(Lib)] public static extern int FPDFPath_SetDrawMode(IntPtr path, int fillmode, int stroke);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_NewTextObj(IntPtr doc, [MarshalAs(UnmanagedType.LPStr)] string font, float fontSize);
    [DllImport(Lib)] public static extern IntPtr FPDFPageObj_CreateTextObj(IntPtr doc, IntPtr font, float fontSize);
    [DllImport(Lib)] public static extern int FPDFText_SetText(IntPtr textObj, [MarshalAs(UnmanagedType.LPWStr)] string text);
    [DllImport(Lib)] public static extern IntPtr FPDFText_LoadFont(IntPtr doc, byte* data, uint size, int fontType, int cid);
    [DllImport(Lib)] public static extern void FPDFFont_Close(IntPtr font);
    [DllImport(Lib)] public static extern void FPDFPageObj_Transform(IntPtr obj, double a, double b, double c, double d, double e, double f);

    // Annotations
    [DllImport(Lib)] public static extern int FPDFPage_GetAnnotCount(IntPtr page);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_GetAnnot(IntPtr page, int index);
    [DllImport(Lib)] public static extern void FPDFPage_CloseAnnot(IntPtr annot);
    [DllImport(Lib)] public static extern IntPtr FPDFPage_CreateAnnot(IntPtr page, int subtype);
    [DllImport(Lib)] public static extern int FPDFPage_RemoveAnnot(IntPtr page, int index);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetSubtype(IntPtr annot);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetColor(IntPtr annot, int type, uint r, uint g, uint b, uint a);
    [DllImport(Lib)] public static extern int FPDFAnnot_AppendAttachmentPoints(IntPtr annot, ref FS_QUADPOINTSF quad);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetRect(IntPtr annot, ref FS_RECTF rect);
    [DllImport(Lib)] public static extern int FPDFAnnot_GetRect(IntPtr annot, out FS_RECTF rect);
    [DllImport(Lib)] public static extern int FPDFAnnot_AddInkStroke(IntPtr annot, FS_POINTF* points, nuint count);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetBorder(IntPtr annot, float hRadius, float vRadius, float width);
    [DllImport(Lib)] public static extern int FPDFAnnot_HasKey(IntPtr annot, [MarshalAs(UnmanagedType.LPStr)] string key);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetStringValue(IntPtr annot, [MarshalAs(UnmanagedType.LPStr)] string key, [MarshalAs(UnmanagedType.LPWStr)] string value);
    [DllImport(Lib)] public static extern uint FPDFAnnot_GetStringValue(IntPtr annot, [MarshalAs(UnmanagedType.LPStr)] string key, byte* buffer, uint buflen);
    [DllImport(Lib)] public static extern int FPDFAnnot_AppendObject(IntPtr annot, IntPtr obj);
    [DllImport(Lib)] public static extern int FPDFAnnot_SetFlags(IntPtr annot, int flags);

    // Forms
    [DllImport(Lib)] public static extern IntPtr FPDFDOC_InitFormFillEnvironment(IntPtr doc, IntPtr formInfo);
    [DllImport(Lib)] public static extern void FPDFDOC_ExitFormFillEnvironment(IntPtr form);
    [DllImport(Lib)] public static extern void FORM_OnAfterLoadPage(IntPtr page, IntPtr form);
    [DllImport(Lib)] public static extern void FORM_OnBeforeClosePage(IntPtr page, IntPtr form);
    [DllImport(Lib)] public static extern void FPDF_FFLDraw(IntPtr form, IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [DllImport(Lib)] public static extern void FPDF_SetFormFieldHighlightColor(IntPtr form, int fieldType, uint color);
    [DllImport(Lib)] public static extern void FPDF_SetFormFieldHighlightAlpha(IntPtr form, byte alpha);
    [DllImport(Lib)] public static extern int FPDFPage_HasFormFieldAtPoint(IntPtr form, IntPtr page, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnMouseMove(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnLButtonDown(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnLButtonUp(IntPtr form, IntPtr page, int modifier, double x, double y);
    [DllImport(Lib)] public static extern int FORM_OnKeyDown(IntPtr form, IntPtr page, int keyCode, int modifier);
    [DllImport(Lib)] public static extern int FORM_OnKeyUp(IntPtr form, IntPtr page, int keyCode, int modifier);
    [DllImport(Lib)] public static extern int FORM_OnChar(IntPtr form, IntPtr page, int ch, int modifier);
    [DllImport(Lib)] public static extern int FORM_ForceToKillFocus(IntPtr form);

    public static string ReadUtf16(Func<IntPtr, uint, uint> getter)
    {
        uint len = getter(IntPtr.Zero, 0);
        if (len <= 2) return "";
        var buf = new byte[len];
        fixed (byte* p = buf) getter((IntPtr)p, len);
        var s = System.Text.Encoding.Unicode.GetString(buf, 0, (int)len);
        return s.TrimEnd('\0');
    }
}
