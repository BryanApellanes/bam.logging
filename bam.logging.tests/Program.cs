using Bam.Console;

namespace Bam.Application
{
    [Serializable]
    class Program 
    {
        static void Main(string[] args)
        {
            // The child process of RemoteLoggerExitShould (bam.logging#16): log, then exit without disposing the logger.
            string? probeFile = Environment.GetEnvironmentVariable(Bam.Logging.Tests.Unit.RemoteLoggerExitShould.ProbeVariable);
            if (!string.IsNullOrEmpty(probeFile))
            {
                Bam.Logging.Tests.Unit.RemoteLoggerExitShould.RunProbe(probeFile);
                return;
            }
            BamConsoleContext.StaticMain(args);
        }
    }
}