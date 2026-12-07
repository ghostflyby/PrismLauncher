// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Net;
using System.Net.Sockets;

namespace FlintLauncher.Tests;

/// <summary>
/// Single allocation source for free TCP ports in tests. <see cref="Reserve"/> binds a
/// <see cref="TcpListener"/> on loopback port 0 and keeps it listening: the port stays held
/// until the caller's real listener takes it over (or the lease is released), closing the
/// probe-then-rebind window the per-class GetFreePort() copies had — between the probe's
/// Stop() and the real listener's Start() any peer test class (xunit parallelizes classes)
/// or a TIME_WAIT entry could yield "address already in use".
/// </summary>
internal static class PortAllocator
{
    /// <summary>Bind an ephemeral loopback port and hold it for the caller.</summary>
    public static PortLease Reserve() => new();

    /// <summary>A held reservation of a free loopback port.</summary>
    internal sealed class PortLease : IDisposable
    {
        private TcpListener? _listener;

        public PortLease()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        /// <summary>The reserved port, still held by the lease.</summary>
        public int Port { get; }

        /// <summary>
        /// Take over the reservation: hands the caller the already-bound, already-listening
        /// TcpListener itself, so no Stop/rebind — and therefore no window — ever happens.
        /// The lease becomes inert and its Dispose is a no-op afterwards.
        /// </summary>
        public TcpListener TakeListener()
        {
            ObjectDisposedException.ThrowIf(_listener is null, this);
            var leased = _listener;
            _listener = null;
            return leased;
        }

        public void Dispose()
        {
            _listener?.Stop();
            _listener = null;
        }
    }
}
