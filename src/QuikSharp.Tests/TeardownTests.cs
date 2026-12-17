// Copyright (c) 2014-2020 QUIKSharp Authors https://github.com/finsight/QUIKSharp/blob/master/AUTHORS.md. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

// One process-wide TraceCapture and static QuikService registry force serial execution.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace QuikSharp.Tests
{
    public sealed class TeardownTests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private MockQuikServer _mock;

        public TeardownTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void U1_StopReturnsOnlyAfterPumpTasksExit()
        {
            var incompleteRounds = new List<int>();

            for (var round = 0; round < 5; round++)
            {
                var service = StartConnected();
                var tasks = Ref.PumpTasks(service);

                var stopwatch = Stopwatch.StartNew();
                var stopped = service.Stop();
                stopwatch.Stop();

                Assert.True(stopped);
                Assert.True(stopwatch.ElapsedMilliseconds <= 8000);

                var incomplete = tasks
                    .Select(Ref.Inner)
                    .Count(inner => inner != null && !inner.IsCompleted);
                incompleteRounds.Add(incomplete);
            }

            Assert.True(
                incompleteRounds.All(x => x == 0),
                "pump tasks still running when Stop() returned, incomplete per round: " +
                string.Join(",", incompleteRounds));
            _output.WriteLine("U1-INCOMPLETE-PUMPS-PER-ROUND = " + string.Join(",", incompleteRounds));
        }

        [Fact]
        public void U2_ResponseTaskIsUnwrappedNotWrapper()
        {
            var service = StartConnected();
            var captured = (Task)Ref.Field(service, "_responseTask");

            service.Stop();

            Assert.False(Ref.IsWrapper(captured),
                "field still holds Task<Task>: async pump is not unwrapped, join cannot see its faults");
            Assert.True(captured.IsCompleted);
            Assert.False(captured.IsFaulted, captured.Exception?.ToString());
        }

        [Fact]
        public void U3_NoPumpFaultsAfterPlannedStop()
        {
            var service = StartConnected();
            var tasks = Ref.PumpTasks(service);

            service.Stop();

            foreach (var task in tasks)
            {
                var inner = Ref.Inner(task);
                if (inner == null)
                    continue;
                try { inner.Wait(3000); }
                catch { /* fault asserted below */ }

                Assert.False(inner.IsFaulted,
                    $"pump faulted at teardown: {inner.Exception?.Flatten()}");
            }
        }

        [Fact]
        public void U4_PendingRequestsCompleteWithCancellationOnStop()
        {
            var (service, port) = StartConnectedWithPort();
            var stopOrders = new StopOrderFunctions(port, null, "127.0.0.1");
            var calls = Enumerable.Range(0, 20).Select(_ => stopOrders.GetStopOrders()).ToArray();

            Assert.True(WaitUntil(() => _mock.RequestLines >= 20, 3000),
                "requests were not registered and sent before teardown");

            service.Stop();

            Assert.True(((IAsyncResult)Task.WhenAll(calls)).AsyncWaitHandle.WaitOne(2000),
                "pending calls did not complete after Stop");

            _output.WriteLine("U4-STATUSES = " +
                string.Join(",", calls.Select(c => c.Status.ToString())) +
                "; base faults = " +
                string.Join(",", calls.Where(c => c.IsFaulted)
                    .Select(c => c.Exception.Flatten().GetBaseException().GetType().Name).Distinct()));

            foreach (var call in calls)
            {
                // Awaiting a cancelled TCS propagates as cancellation, not as a fault.
                bool deliveredAsCancellation =
                    call.Status == TaskStatus.Canceled ||
                    (call.IsFaulted &&
                     call.Exception.Flatten().GetBaseException() is OperationCanceledException);
                Assert.True(deliveredAsCancellation, $"status={call.Status}");
            }
        }

        [Fact]
        public async Task U4b_GetStopOrdersPropagatesCancellationNotNullRef()
        {
            var (service, port) = StartConnectedWithPort();
            var stopOrders = new StopOrderFunctions(port, null, "127.0.0.1");
            var call = stopOrders.GetStopOrders();

            Assert.True(WaitUntil(() => _mock.RequestLines >= 1, 3000));
            service.Stop();

            var fault = await Assert.ThrowsAnyAsync<Exception>(() => call);
            // On master this is the null-response NullReferenceException; patched delivers cancellation.
            Assert.IsAssignableFrom<OperationCanceledException>(fault);
        }

        /// <summary>
        /// Characterization pin. Unplanned callback drop must not raise OnDisconnectedFromQuik:
        /// the reader error is swallowed by the pump loop and the branch that raises the event
        /// is unreachable in this flow. Baseline measured on unpatched master; the patch must
        /// stay silent too.
        /// </summary>
        [Fact]
        public void U5_UnplannedCallbackDropStaysSilent()
        {
            var service = StartConnected();
            var disconnected = EventCounters.HookDisconnected(service);

            _mock.StopAcceptingCallbacks();
            _mock.DropCallbackSockets();
            Thread.Sleep(1500);

            var measured = disconnected();
            _output.WriteLine("U5-BASELINE unplanned-drop OnDisconnectedFromQuik events = " + measured);
            Assert.Equal(0, measured);
        }

        [Fact]
        public void U6_ResponseSweepRaceLeavesNoFaultTraces()
        {
            using (var trace = new TraceCapture())
            {
                trace.Install();
                Trace.TraceError("PROBE-NRE-ROUTING");
                Assert.True(trace.Count("PROBE-NRE-ROUTING") == 1,
                    "TraceError does not reach a custom TraceListener; U6 would be blind");
                var service = StartConnected();

                var responses = Ref.ResponsesOf(service);
                var assembly = typeof(QuikService).Assembly;
                var messageInterface = assembly.GetType("QuikSharp.IMessage");
                var completionSource = typeof(TaskCompletionSource<>).MakeGenericType(messageInterface);
                var messageType = assembly.GetType("QuikSharp.Message`1").MakeGenericType(typeof(string));

                var frames = new List<string>();
                for (var id = 1L; id <= 500L; id++)
                {
                    Ref.AddResponsesEntry(responses, id, Ref.CreatePendingEntry(completionSource, messageType));
                    frames.Add("{\"id\":" + id + ",\"cmd\":\"get_stop_orders\",\"t\":1,\"data\":null}");
                }

                _mock.SendResponse(string.Join("\n", frames));
                Thread.Sleep(2);
                service.Stop();
                Thread.Sleep(800);

                var races =
                    trace.Count("NullReferenceException") +
                    trace.Count("KeyNotFoundException") +
                    trace.Count("InvalidOperationException");
                _output.WriteLine("U6-RACE-TRACES (NRE+KeyNotFound+InvalidOp) = " + races);
                Assert.True(races == 0,
                    $"race traces at teardown sweep: {races}\n{trace.Snapshot()}");
            }
        }

        /// <summary>
        /// Deterministic P3 pin: an expired queued request must not touch the TCS directly.
        /// Master calls the bare SetException on an already completed TCS and leaves an
        /// InvalidOperationException trace.
        /// </summary>
        [Fact]
        public void U6b_ExpiredRequestDoesNotCompleteCompletedTcsDirectly()
        {
            using (var trace = new TraceCapture())
            {
                trace.Install();
                var service = StartConnected();
                var assembly = typeof(QuikService).Assembly;
                var messageInterface = assembly.GetType("QuikSharp.IMessage");
                var messageType = assembly.GetType("QuikSharp.Message`1").MakeGenericType(typeof(string));

                var message = Activator.CreateInstance(
                    messageType, null, "get_stop_orders", DateTime.UtcNow.AddSeconds(-1));
                var id = (int)typeof(QuikService)
                    .GetMethod("GetNewUniqueId", Ref.InstanceAll)
                    .Invoke(service, null);
                messageType.GetProperty("Id").SetValue(message, (long)id);

                var completionSource = typeof(TaskCompletionSource<>).MakeGenericType(messageInterface);
                var entry = Ref.CreatePendingEntry(completionSource, messageType);
                var key = entry.GetType().GetProperty("Key").GetValue(entry);
                key.GetType().GetMethod("TrySetResult").Invoke(key, new object[] { null });

                Ref.AddResponsesEntry(Ref.ResponsesOf(service), id, entry);
                var queue = Ref.Field(service, "EnvelopeQueue");
                queue.GetType()
                    .GetMethod("Add", new[] { messageInterface })
                    .Invoke(queue, new[] { message });

                Thread.Sleep(300);

                _output.WriteLine("U6B-DIRECT-SET-TRACES = " + trace.Count("InvalidOperationException"));
                Assert.True(trace.Count("InvalidOperationException") == 0,
                    "expired request completed a finished TCS directly:\n" + trace.Snapshot());
            }
        }

        [Fact]
        public void U7_StopContractUnderCallbackTrouble()        {
            var service = StartConnected();

            _mock.StopAcceptingCallbacks();
            _mock.DropCallbackSockets();
            Thread.Sleep(200);

            var error = Record.Exception(() => Assert.True(service.Stop()));
            Assert.Null(error);
            Assert.False(service.Stop());
        }

        public void Dispose()
        {
            _mock?.Dispose();
            _mock = null;
        }

        private QuikService StartConnected()
        {
            return StartConnectedWithPort().Item1;
        }

        private (QuikService, int) StartConnectedWithPort()
        {
            var port = Ports.Next();
            _mock?.Dispose();
            _mock = new MockQuikServer(port);
            var service = QuikService.Create(port, "127.0.0.1");
            Assert.True(_mock.ConnectedBoth(5000), "mock QUIK did not observe both channels");
            Thread.Sleep(250);
            return (service, port);
        }

        private static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                    return true;
                Thread.Sleep(25);
            }
            return condition();
        }
    }
}
