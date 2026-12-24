using LancachePrefill.Common;

namespace XboxPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class FullDiskTests
{
    // A file in the place of the log's folder fails the write on every system, as a full disk does.
    [Fact]
    public void ALogThatCannotBeWrittenEndsNothing()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        FileLogger.LogFilePath = Path.Combine(typeof(FullDiskTests).Assembly.Location, "app.log");
        try
        {
            Exception? failure = Record.Exception(() => FileLogger.LogException("Command=login", new InvalidOperationException("refused")));

            Assert.True(failure is null, $"a log line that could not be written ended the command that wrote it: {failure?.GetType().Name}: {failure?.Message}");
        }
        finally
        {
            FileLogger.LogFilePath = previousLogFile;
        }
    }
}
