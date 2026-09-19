namespace Telemetria.Core.Dsp;

public static class DspProvider
{
    /// <summary>
    /// Usa telemetry.dll quando disponível; senão, a implementação C# equivalente.
    /// <paramref name="nativeError"/> explica por que a DLL não foi usada.
    /// </summary>
    public static IDspKernels Create(bool preferNative, out string? nativeError)
    {
        nativeError = null;
        if (!preferNative) return new ManagedDsp();
        return (IDspKernels?)NativeDsp.TryLoad(out nativeError) ?? new ManagedDsp();
    }
}
