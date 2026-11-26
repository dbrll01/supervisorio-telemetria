using System.IO;
using System.Text.Json;

namespace Telemetria.App.Services;

public enum SourceKind
{
    /// <summary>Nós DevKit simulados (quadro de 24 bytes).</summary>
    Simulador,
    /// <summary>Receptor dos nós DevKit pela serial (quadro de 24 bytes).</summary>
    Serial,
    /// <summary>Foguete Prometeu pela USB/serial (quadro de voo de 57 bytes, comando "bin").</summary>
    FogueteSerial,
    /// <summary>Simulador de voo do foguete (quadro de 57 bytes).</summary>
    FogueteSimulador,
}

/// <summary>Configuração persistida em %LOCALAPPDATA%\Supervisorio\settings.json.</summary>
public sealed class AppSettings
{
    public SourceKind Source { get; set; } = SourceKind.Simulador;
    public string? PortName { get; set; }
    public int BaudRate { get; set; } = 115_200;

    /// <summary>Taxa de amostragem nominal de cada nó (Hz) — projeto do filtro e janela.</summary>
    public double SampleRateHz { get; set; } = 240;
    public double CutoffHz { get; set; } = 30;
    public bool ShowFiltered { get; set; } = true;
    public bool UseNativeDsp { get; set; } = true;
    public double GoertzelHz { get; set; } = 60;

    // Limiares de alarme (§13, item 5 — valores provisórios até a definição das grandezas).
    public double Ch0Min { get; set; } = -5;
    public double Ch0Max { get; set; } = 5;
    public double Ch1Min { get; set; } = 0;
    public double Ch1Max { get; set; } = 40;
    public double Ch2Min { get; set; } = 0;
    public double Ch2Max { get; set; } = 2_000;

    // Simulador (modo demonstração).
    public double SimLossPercent { get; set; } = 0.2;
    public double SimCorruptionPercent { get; set; } = 0.1;
    public double SimNoisePercent { get; set; } = 0.2;

    public string DatabasePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Supervisorio", "telemetria.db");

    public string SessionDescription { get; set; } = "";

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Supervisorio", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new();
        }
        catch (Exception)
        {
            // Arquivo corrompido: volta aos padrões em vez de impedir a abertura.
        }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
    }
}
