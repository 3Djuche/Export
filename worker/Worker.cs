using System;
using System.Reflection;

// Windows names the program by its description, in its notifications for one ("Auto Export", not the file name).
[assembly: AssemblyTitle("Auto Export")]
[assembly: AssemblyProduct("Auto Export")]
[assembly: AssemblyVersion("0.1.0.0")]

namespace RRay.Export
{
    // RRay.Export.Worker.exe: runs the list of exports in a SolidWorks of its own, out of sight (Queue.cs and
    // Background.cs in the add-in do the work). --now (the add-in's Export) and --due (the "Auto Export scheduled"
    // task, at a job's time) run the jobs that are due; --all (Run now) runs every waiting job.
    internal static class Worker
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 1 && (args[0] == "--now" || args[0] == "--due")) return AddIn.RunQueue(false);
            if (args.Length == 1 && args[0] == "--all") return AddIn.RunQueue(true);
            if (args.Length >= 1 && args[0] == "--warm") return AddIn.RunQueue(false, args.Length >= 2 ? args[1] : null);
            if (args.Length >= 4 && args[0] == "--shard") return AddIn.RunShard(args[1], args[2], args[3], args.Length >= 5 ? args[4] : "2");
            Console.Error.WriteLine("Usage: RRay.Export.Worker.exe --now | --due | --all | --warm [SLDWORKS.exe] | --shard <job> <result> <stop> [tag]");
            return 2;
        }
    }
}
