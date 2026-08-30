namespace LingoCaption.Models;

/// <summary>经媒体探测确认的视频和默认音轨信息。</summary>
public sealed record VideoMediaInfo(
    string FileName,
    string ContainerFormat,
    TimeSpan Duration,
    long FileSizeBytes,
    int AudioStreamIndex);
