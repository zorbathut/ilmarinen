using System.Collections.Generic;
using System.Net.Sockets;
using System.Net;
using System.Threading.Tasks;
using System;

namespace Ilmarinen.Core.Tests;

/// <summary>
/// A git remote whose connection opens and then never says a word: what a dead link to a real host looks like from the worker's side.
/// </summary>
public sealed class SilentRemote : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<Socket> _accepted = [];

    public SilentRemote()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Url
    {
        get { return $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/silent.git"; }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptSocketAsync();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                // Disposed: the test is over.
                return;
            }

            lock (_accepted)
            {
                _accepted.Add(socket);
            }
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        lock (_accepted)
        {
            foreach (var socket in _accepted)
            {
                socket.Dispose();
            }
        }
    }
}
