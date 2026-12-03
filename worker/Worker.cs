using System;

namespace AutoExport
{
    // AutoExport.Worker.exe: runs an export in a SolidWorks of its own, out of sight (Background.cs in the add-in
    // does the work). Started by the add-in with the job file, it reports in JSON lines on its standard output.
    // With --overnight (from the "Auto Export overnight" scheduled task), it runs the waiting overnight jobs
    // (Overnight.cs).
    internal static class Worker
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 1)
            {
                Console.Error.WriteLine("Usage: AutoExport.Worker.exe <job file> | --overnight");
                return 2;
            }
            if (args[0] == "--overnight") return AddIn.RunOvernight();
            return AddIn.RunInBackground(args[0]);
        }
    }
}
