using System;
using System.Reflection;

// Windows names the program by its description, in its notifications for one ("RRay Export", not the file name).
[assembly: AssemblyTitle("RRay Export")]
[assembly: AssemblyProduct("RRay Export")]
[assembly: AssemblyVersion("0.1.0.0")]

namespace RRay.Export
{
    // RRay.Export.Worker.exe: runs the list of exports in a SolidWorks of its own, out of sight (Queue.cs and
    // Background.cs in the add-in do the work). --now (the add-in's Export) and --due (the "RRay Export scheduled"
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
            if (args.Length >= 2 && args[0] == "--run-job")
            {
                string specFile = args[1];
                string manifestFile = null, stopFile = null, logTag = null;
                for (int i = 2; i < args.Length; i++)
                {
                    if ((args[i] == "--manifest" || args[i] == "-m") && i + 1 < args.Length) manifestFile = args[++i];
                    else if (args[i] == "--stop" && i + 1 < args.Length) stopFile = args[++i];
                    else if (args[i] == "--log" && i + 1 < args.Length) logTag = args[++i];
                }
                return AddIn.RunHeadlessJob(specFile, manifestFile, stopFile, logTag);
            }
            Console.Error.WriteLine("Usage: RRay.Export.Worker.exe --now | --due | --all | --warm [SLDWORKS.exe] | --shard <job> <result> <stop> [tag] | --run-job <spec.json> [--manifest <out.json>] [--stop <stop.flag>] [--log <tag>]");
            return 2;
        }
    }
}
