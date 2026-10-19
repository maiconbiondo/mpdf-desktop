using System.Runtime.InteropServices;

namespace mPdf.App.Services;

/// Abrir imagens (Task 1): "este Windows tem decodificador WIC para o formato X?" — pergunta feita ao
/// PRÓPRIO WIC (`IWICImagingFactory::CreateDecoder` pelo GUID do contêiner), não ao registro: os codecs
/// WebP/HEIF da Microsoft Store são pacotes MSIX (COM empacotado) e NÃO aparecem em
/// `HKCR\CLSID\{7ED96837-...}\Instance` (medido nesta máquina: lá só constam Raw e JPEG XL, com WebP e
/// HEIF instalados e funcionando). Usado (1) para traduzir a falha de decodificação de .webp/.heic em
/// "instale a extensão" SÓ quando o codec realmente falta (codec presente + falha = arquivo corrompido)
/// e (2) para os testes condicionais. Interop mínimo por vtable (sem [ComImport]) — só o slot 7.
internal static class WicCodecs
{
    public static readonly Guid Webp = new("e094b0e2-67f2-45b3-b0ea-115337ca7cf3"); // GUID_ContainerFormatWebp
    public static readonly Guid Heif = new("e1e62521-6787-405b-a339-500715b5763f"); // GUID_ContainerFormatHeif

    private static readonly Guid ClsidWicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid IidWicImagingFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");

    private const uint ClsctxInprocServer = 0x1;
    private const uint CoinitMultithreaded = 0x0;
    private const int SOk = 0, SFalse = 1;

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr ppv);

    // IWICImagingFactory::CreateDecoder(REFGUID guidContainerFormat, const GUID* pguidVendor, IWICBitmapDecoder**)
    // — slot 7 da vtable (0-2 IUnknown; 3 FromFilename; 4 FromStream; 5 FromFileHandle; 6 ComponentInfo).
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateDecoderFn(IntPtr self, in Guid container, IntPtr vendor, out IntPtr decoder);

    /// `true` se o WIC consegue criar um decodificador para o contêiner. Qualquer falha de COM -> `false`.
    public static bool TemDecodificador(Guid container)
    {
        int init = CoInitializeEx(IntPtr.Zero, CoinitMultithreaded); // RPC_E_CHANGED_MODE (STA) também serve
        try
        {
            if (CoCreateInstance(ClsidWicImagingFactory, IntPtr.Zero, ClsctxInprocServer, IidWicImagingFactory, out var factory) != SOk
                || factory == IntPtr.Zero)
                return false;
            try
            {
                IntPtr vtbl = Marshal.ReadIntPtr(factory);
                var create = Marshal.GetDelegateForFunctionPointer<CreateDecoderFn>(Marshal.ReadIntPtr(vtbl, 7 * IntPtr.Size));
                int hr = create(factory, container, IntPtr.Zero, out var decoder);
                if (decoder != IntPtr.Zero) Marshal.Release(decoder);
                return hr == SOk;
            }
            finally { Marshal.Release(factory); }
        }
        catch { return false; }
        finally { if (init is SOk or SFalse) CoUninitialize(); }
    }
}
