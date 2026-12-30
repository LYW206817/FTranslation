namespace FastTranslation.Core.Documents;

/// <summary>文档先写同目录临时文件，完成后用不覆盖的移动操作占用最终文件名。</summary>
internal static class DocumentOutput
{
    internal static async Task<string> WriteUniqueAsync(DocumentJob job, IDocumentTranslator translator,
        IReadOnlyList<DocumentSegment> segments, CancellationToken cancellationToken)
    {
        var prefix = Path.ChangeExtension(job.OutputPath, null);
        var extension = Path.GetExtension(job.OutputPath);
        for (var number = 1; ; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = number == 1 ? job.OutputPath : $"{prefix} ({number}){extension}";
            if (File.Exists(path) || Directory.Exists(path)) continue;
            try
            {
                await translator.WriteBackAsync(job.SourcePath, path, segments, cancellationToken).ConfigureAwait(false);
                return path;
            }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path))
            {
                // 探测后另一个导出已抢先写入。只换名重做本地回写，不再送译。
            }
        }
    }

    internal static async Task WriteNewAsync(string outputPath, Func<Stream, Task> write,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 65536, useAsync: true);
        try
        {
            await using (file.ConfigureAwait(false))
            {
                await write(file).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, outputPath, overwrite: false);
        }
        finally
        {
            RemoveTemporary(temporary);
        }
    }

    internal static void RemoveTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 暂时被其他程序占用时保留原本的异常或已提交的结果。
            System.Diagnostics.Debug.WriteLine($"document cleanup: {error.GetType().Name}");
        }
    }
}
