// Copyright (c) 2014-2020 QUIKSharp Authors https://github.com/finsight/QUIKSharp/blob/master/AUTHORS.md. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace QuikSharp.Tests
{
    /// <summary>
    /// Loopback stand-in for the QUIK Lua bridge. Speaks the line protocol on two ports,
    /// never talks to a real terminal. Accept counters, request drain, scripted pushes and
    /// accept/drop control drive the teardown tests.
    /// </summary>
    internal sealed class MockQuikServer : IDisposable
    {
        private static readonly Encoding Cp1251;

        private readonly TcpListener _response;
        private readonly TcpListener _callback;
        private readonly object _sync = new object();
        private readonly List<NetworkStream> _responseStreams = new List<NetworkStream>();
        private readonly List<NetworkStream> _callbackStreams = new List<NetworkStream>();
        private volatile bool _acceptCallbacks = true;
        private volatile bool _disposed;
        private int _responseConnections;
        private int _callbackConnections;
        private int _requestLines;

        static MockQuikServer()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Cp1251 = Encoding.GetEncoding(1251);
        }

        public MockQuikServer(int responsePort)
        {
            _response = new TcpListener(IPAddress.Loopback, responsePort);
            _callback = new TcpListener(IPAddress.Loopback, responsePort + 1);
            _response.Start();
            _callback.Start();
            Task.Run(AcceptResponsesLoop);
            Task.Run(AcceptCallbacksLoop);
        }

        public int ResponseConnections { get { lock (_sync) return _responseConnections; } }
        public int CallbackConnections { get { lock (_sync) return _callbackConnections; } }
        public int RequestLines { get { lock (_sync) return _requestLines; } }

        public bool ConnectedBoth(int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                lock (_sync)
                {
                    if (_responseConnections > 0 && _callbackConnections > 0)
                        return true;
                }
                Thread.Sleep(25);
            }
            return false;
        }

        public void StopAcceptingCallbacks()
        {
            lock (_sync)
            {
                _acceptCallbacks = false;
                _callback.Stop();
            }
        }

        /// <summary>Client-side Close() cannot see this drop; reads unblock with IOException.</summary>
        public void DropCallbackSockets()
        {
            lock (_sync)
            {
                foreach (var stream in _callbackStreams)
                    try { stream.Dispose(); } catch { /* mock drop must never throw */ }
                _callbackStreams.Clear();
            }
        }

        public void SendResponse(string json) { SendLines(_responseStreams, json); }
        public void SendCallback(string json) { SendLines(_callbackStreams, json); }

        private void SendLines(List<NetworkStream> targets, string json)
        {
            var bytes = Cp1251.GetBytes(json + "\n");
            lock (_sync)
            {
                foreach (var stream in targets)
                {
                    try
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush();
                    }
                    catch
                    {
                        // The service may already be gone; the drop is a legitimate outcome here.
                    }
                }
            }
        }

        private void AcceptResponsesLoop()
        {
            while (!_disposed)
            {
                TcpClient client;
                try { client = _response.AcceptTcpClient(); }
                catch { return; }

                lock (_sync) _responseConnections++;
                var stream = client.GetStream();
                lock (_sync) _responseStreams.Add(stream);
                Task.Run(() => Drain(stream));
            }
        }

        private void AcceptCallbacksLoop()
        {
            while (!_disposed && _acceptCallbacks)
            {
                TcpClient client;
                try { client = _callback.AcceptTcpClient(); }
                catch { return; }

                lock (_sync) _callbackConnections++;
                var stream = client.GetStream();
                lock (_sync) _callbackStreams.Add(stream);
            }
        }

        private void Drain(NetworkStream stream)
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (!_disposed)
                {
                    var read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        return;
                    var text = Cp1251.GetString(buffer, 0, read);
                    var count = 0;
                    foreach (var ch in text)
                        if (ch == '\n')
                            count++;
                    lock (_sync) _requestLines += count;
                }
            }
            catch
            {
                // Closed by the service or by Dispose; draining is best effort.
            }
        }

        public void Dispose()
        {
            _disposed = true;
            try { _response.Stop(); } catch { }
            try { _callback.Stop(); } catch { }
            lock (_sync)
            {
                foreach (var stream in _responseStreams)
                    try { stream.Dispose(); } catch { }
                foreach (var stream in _callbackStreams)
                    try { stream.Dispose(); } catch { }
                _responseStreams.Clear();
                _callbackStreams.Clear();
            }
        }
    }
}
