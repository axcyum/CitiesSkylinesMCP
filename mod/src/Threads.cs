using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using ColossalFramework;
using UnityEngine;

namespace CitiesSkylinesMCP
{
    /// <summary>A unit of work executed on another thread, with a result the caller can wait for.</summary>
    public sealed class Job
    {
        readonly ManualResetEvent done = new ManualResetEvent(false);
        public object Result;
        public Exception Error;
        public volatile bool Abandoned;

        public void Complete(object result)
        {
            Result = result;
            done.Set();
        }

        public void Fail(Exception e)
        {
            Error = e;
            done.Set();
        }

        public bool Wait(int timeoutMs) => done.WaitOne(timeoutMs, false);

        public object GetResult(int timeoutMs, string where)
        {
            if (!Wait(timeoutMs))
            {
                Abandoned = true;
                throw new McpError("Timed out after " + timeoutMs + " ms waiting for the " + where + " (the game may be loading, frozen or minimized without run-in-background).");
            }
            if (Error != null)
            {
                if (Error is McpError) throw new McpError(Error.Message);
                throw new TargetThreadException(Error);
            }
            return Result;
        }
    }

    /// <summary>Wraps an exception thrown on the main or simulation thread so the original stack is preserved.</summary>
    public sealed class TargetThreadException : Exception
    {
        public TargetThreadException(Exception inner) : base(inner.GetType().Name + ": " + inner.Message, inner) { }
    }

    /// <summary>Unity component that drains the main thread work queue every frame.</summary>
    public sealed class McpBehaviour : MonoBehaviour
    {
        internal static readonly Queue<Action> Queue = new Queue<Action>();
        internal static McpBehaviour Instance;
        readonly List<Action> batch = new List<Action>();

        void Awake() { Instance = this; }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        void Update()
        {
            lock (Queue)
            {
                while (Queue.Count > 0) batch.Add(Queue.Dequeue());
            }
            for (int i = 0; i < batch.Count; i++)
            {
                try { batch[i](); }
                catch (Exception e) { McpRuntime.Log("Main thread job crashed: " + e); }
            }
            batch.Clear();
        }
    }

    public static class Threads
    {
        public static int DefaultTimeoutMs = 30000;

        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == McpRuntime.MainThreadId;

        public static bool IsSimulationThread
        {
            get
            {
                if (!Singleton<SimulationManager>.exists) return false;
                var t = Singleton<SimulationManager>.instance.m_simulationThread;
                return t != null && t == Thread.CurrentThread;
            }
        }

        /// <summary>Runs a function on the Unity main thread and waits for its result.</summary>
        public static T Main<T>(Func<T> func, int timeoutMs = -1)
        {
            if (IsMainThread) return func();
            if (McpBehaviour.Instance == null) throw new McpError("MCP dispatcher is not running (mod disabled?)");
            var job = new Job();
            lock (McpBehaviour.Queue)
            {
                McpBehaviour.Queue.Enqueue(() =>
                {
                    if (job.Abandoned) return;
                    try { job.Complete(func()); }
                    catch (Exception e) { job.Fail(e); }
                });
            }
            return (T)job.GetResult(timeoutMs < 0 ? DefaultTimeoutMs : timeoutMs, "main thread");
        }

        public static void Main(Action action, int timeoutMs = -1)
        {
            Main<object>(() => { action(); return null; }, timeoutMs);
        }

        /// <summary>Runs a function on the simulation thread (between simulation steps) and waits for its result.</summary>
        public static T Sim<T>(Func<T> func, int timeoutMs = -1)
        {
            if (IsSimulationThread) return func();
            if (!Singleton<SimulationManager>.exists) throw new McpError("SimulationManager is not available yet");
            var job = new Job();
            Singleton<SimulationManager>.instance.AddAction("CitiesSkylinesMCP", () =>
            {
                if (job.Abandoned) return;
                try { job.Complete(func()); }
                catch (Exception e) { job.Fail(e); }
            });
            return (T)job.GetResult(timeoutMs < 0 ? DefaultTimeoutMs : timeoutMs, "simulation thread");
        }

        public static void Sim(Action action, int timeoutMs = -1)
        {
            Sim<object>(() => { action(); return null; }, timeoutMs);
        }

        /// <summary>Starts a coroutine on the main thread. The coroutine must call job.Complete / job.Fail.</summary>
        public static object Coroutine(Func<Job, IEnumerator> factory, int timeoutMs = -1)
        {
            var job = new Job();
            Main<object>(() =>
            {
                var host = McpBehaviour.Instance;
                if (host == null) throw new McpError("MCP dispatcher is not running");
                host.StartCoroutine(Guard(job, factory(job)));
                return null;
            });
            return job.GetResult(timeoutMs < 0 ? DefaultTimeoutMs : timeoutMs, "main thread coroutine");
        }

        static IEnumerator Guard(Job job, IEnumerator inner)
        {
            while (true)
            {
                object current;
                try
                {
                    if (!inner.MoveNext()) break;
                    current = inner.Current;
                }
                catch (Exception e)
                {
                    job.Fail(e);
                    yield break;
                }
                yield return current;
            }
            if (!job.Wait(0)) job.Complete(null);
        }

        /// <summary>Runs an IEnumerator style game action (e.g. DistrictManager.SetDistrictName) to completion on the simulation thread.</summary>
        public static void Drain(IEnumerator e)
        {
            while (e.MoveNext()) { }
        }
    }
}
