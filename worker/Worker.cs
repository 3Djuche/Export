using System;

namespace AutoExport
{
    // AutoExport.Worker.exe: runs the list of exports in a SolidWorks of its own, out of sight (Overnight.cs and
    // Background.cs in the add-in do the work). --now (the add-in's Export) and --due (the "Auto Export scheduled"
    // task, at a job's time) run the jobs that are due; --all (Run now) runs every waiting job. --overnight is the
    // earlier daily task's: as --due.
    internal static class Worker
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 1 && (args[0] == "--now" || args[0] == "--due" || args[0] == "--overnight")) return AddIn.RunQueue(false);
            if (args.Length == 1 && args[0] == "--all") return AddIn.RunQueue(true);
            Console.Error.WriteLine("Usage: AutoExport.Worker.exe --now | --due | --all");
            return 2;
        }
    }
}
