using System.ComponentModel.DataAnnotations;

namespace MainService.Data;

// Uwaga: wartości dopisujemy NA KOŃCU — EF zapisuje enum jako int, więc zmiana
// kolejności zepsułaby już zapisane rekordy. Transcribing = 5.
public enum JobStatus { Queued, Transcribed, Summarized, Ready, Failed, Transcribing }

/// <summary>Etap pipeline, w którym zadanie aktualnie się znajduje (odwzorowanie kolejek RabbitMQ).</summary>
public enum JobStage { Transcribe, Summarize, Index, Done }

public class Recording
{
    public int Id { get; set; }
    [Required] public string SourceName { get; set; } = "";
    public string FileId { get; set; } = "";
    public string AudioNode { get; set; } = "local";
    public string Folder { get; set; } = "/";
    public string? Checksum { get; set; }
    public long SizeBytes { get; set; }
    public string StoredPath { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Job? Job { get; set; }
    public Transcript? Transcript { get; set; }
    public Summary? Summary { get; set; }
}

public class Job
{
    public int Id { get; set; }
    public int RecordingId { get; set; }
    public Recording? Recording { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Queued;
    public JobStage Stage { get; set; } = JobStage.Transcribe;
    public string? Error { get; set; }
    public int RetryCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class Transcript
{
    public int Id { get; set; }
    public int RecordingId { get; set; }
    public Recording? Recording { get; set; }
    public string Language { get; set; } = "";
    public double? Confidence { get; set; }
    public double DurationSec { get; set; }
    public string Path { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class Summary
{
    public int Id { get; set; }
    public int RecordingId { get; set; }
    public Recording? Recording { get; set; }
    public string Text { get; set; } = "";
    public string Decisions { get; set; } = "";
    public string Tasks { get; set; } = "";
    public string Model { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
