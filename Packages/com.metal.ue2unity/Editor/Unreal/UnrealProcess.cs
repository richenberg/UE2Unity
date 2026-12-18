using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace UE2Unity.Editor.Unreal
{
    public enum LogLevel { Info, Warning, Error }

    /// <summary>Runs a Python script inside a headless Unreal Editor and streams its log to the main thread.</summary>
    public sealed class UnrealProcess
    {
        readonly ConcurrentQueue<(LogLevel, string)> _pending = new();
        Process _proc;

        public event Action<LogLevel, string> Log;
        public bool IsRunning => _proc != null && !_proc.HasExited;

        public Task<int> RunPythonAsync(string engineRoot, string uproject, string scriptPath,
            IDictionary<string, string> env, CancellationToken ct = default)
        {
            var psi = new ProcessStartInfo
            {
                FileName = UnrealLocator.EditorCmdPath(engineRoot),
                Arguments = $"\"{uproject}\" -run=pythonscript \"-script={scriptPath.Replace('\\', '/')}\" " +
                            "-EnablePlugins=PythonScriptPlugin,EditorScriptingUtilities,GeometryScripting " +
                            "-unattended -nop4 -nosplash -NullRHI -stdout -FullStdOutLogOutput",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;

            var tcs = new TaskCompletionSource<int>();
            _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _proc.OutputDataReceived += (_, e) => Enqueue(e.Data);
            _proc.ErrorDataReceived += (_, e) => Enqueue(e.Data);
            _proc.Exited += (_, _) =>
            {
                try { _proc.WaitForExit(); } catch { /* flushes async stdout */ }
                tcs.TrySetResult(_proc.ExitCode);
            };

            EditorApplication.update += Pump;
            Emit(LogLevel.Info, $"> {psi.FileName} {psi.Arguments}");
            _proc.Start();
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();

            ct.Register(Cancel);
            return Finish(tcs.Task);
        }

        // Called from the main thread; Unity's sync context resumes us there.
        async Task<int> Finish(Task<int> exited)
        {
            try { return await exited; }
            finally { Pump(); EditorApplication.update -= Pump; }
        }

        /// <summary>
        /// Runs a script in a full Unreal Editor rendering offscreen (needed for skeletal-mesh
        /// FBX export, which asserts in commandlet/NullRHI mode). Progress is read by tailing
        /// <paramref name="logFile"/>, written by the script as "LEVEL|message" lines.
        /// The script must call unreal.SystemLibrary.quit_editor() when done.
        /// </summary>
        /// <param name="keepTicking">The script returns early and works from a Slate tick callback (capture.py).
        /// It is then started with -ExecCmds="py ...": with -ExecutePythonScript the 5.8 editor quits as soon as
        /// the script returns.</param>
        public Task<int> RunEditorPythonAsync(string engineRoot, string uproject, string scriptPath,
            IDictionary<string, string> env, string logFile, CancellationToken ct = default, bool keepTicking = false)
        {
            var exe = Path.Combine(engineRoot, "Engine", "Binaries", "Win64", "UnrealEditor.exe");
            var script = scriptPath.Replace('\\', '/');
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"\"{uproject}\" " + (keepTicking ? $"\"-ExecCmds=py {script}\" " : $"\"-ExecutePythonScript={script}\" ") +
                            "-EnablePlugins=PythonScriptPlugin,EditorScriptingUtilities,GeometryScripting " +
                            "-unattended -nop4 -nosplash -RenderOffscreen -NoSound",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
            psi.EnvironmentVariables["UE2UNITY_QUIT"] = "1";
            if (File.Exists(logFile)) File.Delete(logFile);

            var tcs = new TaskCompletionSource<int>();
            _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _proc.Exited += (_, _) => tcs.TrySetResult(_proc.ExitCode);

            long pos = 0;
            void Tail()
            {
                if (!File.Exists(logFile)) return;
                try
                {
                    using var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (fs.Length <= pos) return;
                    fs.Seek(pos, SeekOrigin.Begin);
                    using var sr = new StreamReader(fs);
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (line.Length < 2 || line[1] != '|') continue;
                        var lvl = line[0] == 'E' ? LogLevel.Error : line[0] == 'W' ? LogLevel.Warning : LogLevel.Info;
                        if (line[0] != 'D') _pending.Enqueue((lvl, line.Substring(2)));
                    }
                    pos = fs.Length;
                }
                catch (IOException) { /* being written; retry next tick */ }
            }

            EditorApplication.update += Pump;
            EditorApplication.update += Tail;
            Emit(LogLevel.Info, "Abrindo a Unreal (offscreen)…");
            _proc.Start();
            ct.Register(Cancel);
            return FinishEditor(tcs.Task, Tail);
        }

        async Task<int> FinishEditor(Task<int> exited, EditorApplication.CallbackFunction tail)
        {
            try { return await exited; }
            finally { tail(); Pump(); EditorApplication.update -= tail; EditorApplication.update -= Pump; }
        }

        public void Cancel()
        {
            try { if (IsRunning) _proc.Kill(); } catch { /* already gone */ }
        }

        void Enqueue(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            // Keep the console readable: only our lines, warnings and errors.
            var lvl = line.Contains("Error:") || line.Contains("LogPython: Error") ? LogLevel.Error
                    : line.Contains("Warning:") ? LogLevel.Warning : LogLevel.Info;
            if (lvl == LogLevel.Info && !line.Contains("[UE2Unity]") && !line.Contains("LogInit: Display: Success")) return;
            _pending.Enqueue((lvl, StripTimestamp(line)));
        }

        static string StripTimestamp(string l) =>
            l.StartsWith("[") && l.IndexOf(']', l.IndexOf(']') + 1) is var i and > 0 ? l[(i + 1)..] : l;

        void Pump()
        {
            while (_pending.TryDequeue(out var item)) Emit(item.Item1, item.Item2);
        }

        void Emit(LogLevel l, string m) => Log?.Invoke(l, m);
    }
}
