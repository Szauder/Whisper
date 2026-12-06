namespace MainService.Config;

public enum AppMode { Vulnerable, Hardened }

public class AppOptions
{
    public const string Section = "App";
    public string Mode { get; set; } = "vulnerable";
    public string Database { get; set; } = "Data Source=../app-data/app.db";
    public string StoragePath { get; set; } = "../storage";              // usługa główna (trwałe)
    public string AudioIncomingPath { get; set; } = "../.audio-node/incoming"; // usługa pomocnicza (robocze)
    public int MaxFileMb { get; set; } = 512;
    public string[] AllowedExtensions { get; set; } = new[] { ".mp3", ".mp4", ".wav" };

    public AppMode ModeEnum =>
        string.Equals(Mode, "hardened", StringComparison.OrdinalIgnoreCase)
            ? AppMode.Hardened : AppMode.Vulnerable;
}

public class PipelineOptions
{
    public const string Section = "Pipeline";
    // Bez kolejkowania (uwagi.txt pkt 2): 1 zadanie naraz na etap, brak prefetchu „w przód".
    public int Prefetch { get; set; } = 1;
    public int TranscribeConcurrency { get; set; } = 1;
    public int SummarizeConcurrency { get; set; } = 1;
    public int IndexConcurrency { get; set; } = 1;
    public int MaxRetries { get; set; } = 1;
}

public class WhisperOptions
{
    public const string Section = "Whisper";
    public string CliPath { get; set; } = "";
    public string ModelPath { get; set; } = "";
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string Language { get; set; } = "auto";
    public int Threads { get; set; } = 6;
}

public class LlmOptions
{
    public const string Section = "Llm";
    public string BaseUrl { get; set; } = "http://localhost:8081/v1";
    public string Model { get; set; } = "qwen2.5-3b-instruct";
    public string ApiKey { get; set; } = "lm-studio";
    public int SummaryMaxTokens { get; set; } = 700;
    public int ChatMaxTokens { get; set; } = 900;
    public double Temperature { get; set; } = 0.3;
    public int TimeoutSeconds { get; set; } = 600;
}

public class StorageOptions
{
    public const string Section = "Storage";
    // Adres usługi Storage (jedyny zapisujący pliki na współdzielonym folderze).
    public string BaseUrl { get; set; } = "http://localhost:5080";
}

public class RabbitOptions
{
    public const string Section = "Rabbit";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    // prefetch=1 + ręczny ack (kontrakt): konsument bierze jedno zadanie naraz.
    public int Prefetch { get; set; } = 1;
}

public class NodesOptions
{
    public const string Section = "Nodes";
    // Adres zdalnej usługi transkrypcji (proxy-audio / NODE-AUDIO). Gdy ustawiony, transkrypcja
    // idzie po HTTP do tej usługi; gdy pusty, używany jest lokalny whisper.cpp (WhisperService).
    public string AudioUrl { get; set; } = "";
    // Adres usługi LLM (proxy-text / NODE-LLM) — informacyjnie. LLM podłączamy przez Llm:BaseUrl.
    public string LlmUrl { get; set; } = "";
    // Limit czasu zdalnej transkrypcji (długie nagrania).
    public int AudioTimeoutSeconds { get; set; } = 3600;
}

public class RagOptions
{
    public const string Section = "Rag";
    public int TopK { get; set; } = 6;
    public int ChunkChars { get; set; } = 1200;
    public int ChunkOverlap { get; set; } = 150;
}

public class SecurityOptions
{
    public const string Section = "Security";
    public string[] PowerShellAllowlist { get; set; } = Array.Empty<string>();
    public int PowerShellTimeoutSeconds { get; set; } = 20;
}
