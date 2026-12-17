// Copyright (c) 2014-2020 QUIKSharp Authors https://github.com/finsight/QUIKSharp/blob/master/AUTHORS.md. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace QuikSharp.Tests
{
    internal static class Ports
    {
        private static int _next = 47100;

        public static int Next() => Interlocked.Add(ref _next, 2) - 2;
    }

    /// <summary>
    /// Reflection access to private teardown state and pump tasks. IMessage is internal,
    /// so every contact with it goes through reflection without naming it statically.
    /// </summary>
    internal static class Ref
    {
        public static readonly BindingFlags InstanceAll =
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        public static object Field(object target, string name)
        {
            return target.GetType().GetField(name, InstanceAll).GetValue(target);
        }

        public static Task[] PumpTasks(QuikService service)
        {
            return new[]
            {
                (Task)Field(service, "_requestTask"),
                (Task)Field(service, "_responseTask"),
                (Task)Field(service, "_callbackReceiverTask"),
                (Task)Field(service, "_callbackInvokerTask"),
            };
        }

        /// <summary>
        /// On the unpatched master a pump field holds the Task&lt;Task&gt; wrapper.
        /// Unwrap it when available so both builds are compared on the same subject.
        /// </summary>
        public static Task Inner(Task captured)
        {
            if (captured is Task<Task> outer && outer.IsCompleted)
                return outer.Result;
            return captured;
        }

        public static bool IsWrapper(Task captured) => captured is Task<Task>;

        public static object EventsOf(QuikService service)
        {
            var property = typeof(QuikService).GetProperty("Events", InstanceAll);
            return property.GetValue(service);
        }

        public static object ResponsesOf(QuikService service)
        {
            var field = typeof(QuikService).GetField("Responses", InstanceAll);
            return field.GetValue(service);
        }

        public static void AddResponsesEntry(object responses, long id, object keyValuePair)
        {
            var indexer = responses.GetType().GetProperty("Item", InstanceAll);
            indexer.SetValue(responses, keyValuePair, new object[] { id });
        }

        public static object CreatePendingEntry(Type messageTaskCompletionSource, Type responseClrType)
        {
            var completionSource = Activator.CreateInstance(messageTaskCompletionSource);
            var pairType = typeof(KeyValuePair<,>).MakeGenericType(messageTaskCompletionSource, typeof(Type));
            return Activator.CreateInstance(pairType, completionSource, responseClrType);
        }
    }

    internal sealed class TraceCapture : TraceListener, IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines =
            new System.Collections.Concurrent.ConcurrentQueue<string>();

        public override void Write(string message) { Enqueue(message); }
        public override void WriteLine(string message) { Enqueue(message); }

        // Non-virtual on the base listener: kept to be reached even if a runtime dispatches by type.
        public void TraceError(string message) { Enqueue(message); }
        public void TraceWarning(string message) { Enqueue(message); }

        private void Enqueue(string message) { _lines.Enqueue(message ?? string.Empty); }

        public void Install() { Trace.Listeners.Add(this); }
        public void Remove() { Trace.Listeners.Remove(this); }

        public int Count(string substring)
        {
            var count = 0;
            foreach (var line in _lines)
                if (line.Contains(substring))
                    count++;
            return count;
        }

        public string Snapshot()
        {
            var text = string.Join("\n---\n", _lines.ToArray());
            return text.Length > 6000 ? text.Substring(0, 6000) : text;
        }

        public new void Dispose() { Remove(); }
    }

    internal static class EventCounters
    {
        /// <summary>QuikEvents is public; the service.Events property is not.</summary>
        public static Func<int> HookDisconnected(QuikService service)
        {
            var events = Ref.EventsOf(service);
            var counter = new Counter();
            var handlerEvent = events.GetType().GetEvent("OnDisconnectedFromQuik");
            var handler = Delegate.CreateDelegate(
                handlerEvent.EventHandlerType, counter, counter.GetType().GetMethod("Increment"));
            handlerEvent.AddEventHandler(events, handler);
            return () => counter.Value;
        }
    }

    internal sealed class Counter
    {
        private int _value;
        public int Value => Volatile.Read(ref _value);
        public void Increment() => Interlocked.Increment(ref _value);
    }
}
