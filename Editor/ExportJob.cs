using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace Unemo.Export
{
    internal sealed class ExportJob : IDisposable
    {
        static ExportJob interactive;
        internal static bool Running => interactive != null;
        readonly PackageArchive output;
        readonly Exporter exporter;
        readonly IEnumerator<int> steps;
        readonly string destination;
        bool finishing, canceled, finished;
        int progress;
        double nextReport;

        ExportJob(string path, IEnumerable<string> selection, bool includeScripts, bool bakeParticles)
        {
            destination = path;
            output = new PackageArchive(path);
            exporter = new Exporter(output, includeScripts, bakeParticles);
            steps = exporter.Collect(selection).GetEnumerator();
        }

        internal static int Start(string path, IEnumerable<string> selection, bool includeScripts, bool bakeParticles = false)
        {
            if (Running) throw new InvalidOperationException("An Unemo export is already running.");
            var job = new ExportJob(path, selection, includeScripts, bakeParticles);
            interactive = job;
            job.progress = Progress.Start("Export Unemo package", "Finding assets");
            Progress.RegisterCancelCallback(job.progress, job.Cancel);
            EditorApplication.update += job.Tick;
            AssemblyReloadEvents.beforeAssemblyReload += job.Abort;
            EditorApplication.quitting += job.Abort;
            return job.progress;
        }

        bool Cancel()
        {
            if (finished) return false;
            canceled = true;
            output.Cancel();
            return true;
        }

        bool Step()
        {
            output.Check();
            if (canceled) throw new OperationCanceledException();
            if (finishing)
            {
                output.Publish();
                Debug.Log("Unemo export complete: " + destination);
                return false;
            }
            if (!steps.MoveNext())
            {
                finishing = true;
                output.Flush(exporter.Catalog);
            }
            else if (output.Full) output.Flush();
            return true;
        }

        void Tick()
        {
            try
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode) Cancel();
                var slice = Stopwatch.StartNew();
                while (!output.Busy && slice.ElapsedMilliseconds < 8)
                    if (!Step()) { Finish(Progress.Status.Succeeded); return; }
                if (EditorApplication.timeSinceStartup >= nextReport && !canceled)
                {
                    Progress.Report(progress, -1f, exporter.FileCount + " source files · " + exporter.CurrentPath);
                    nextReport = EditorApplication.timeSinceStartup + .2;
                }
            }
            catch (OperationCanceledException) { Finish(Progress.Status.Canceled); }
            catch (Exception e) { Debug.LogException(e); Finish(Progress.Status.Failed); }
        }

        void Abort()
        {
            Cancel();
            Finish(Progress.Status.Canceled);
        }

        void Finish(Progress.Status status)
        {
            if (finished) return;
            finished = true;
            Progress.UnregisterCancelCallback(progress);
            EditorApplication.update -= Tick;
            AssemblyReloadEvents.beforeAssemblyReload -= Abort;
            EditorApplication.quitting -= Abort;
            interactive = null;
            try { Dispose(); }
            finally { Progress.Finish(progress, status); }
        }

        internal static void RunBlocking(string path, string[] selection, bool includeScripts, bool bakeParticles = false)
        {
            if (Running) throw new InvalidOperationException("An Unemo export is already running.");
            using (var job = new ExportJob(path, selection, includeScripts, bakeParticles))
                while (true)
                {
                    if (job.output.Busy) { Thread.Sleep(1); continue; }
                    if (!job.Step()) return;
                }
        }

        public void Dispose()
        {
            try { steps.Dispose(); } // closes any preview scene on the editor thread
            finally { output.Dispose(); }
        }
    }
}
