// Copyright © 2026, Oracle and/or its affiliates.
//
// This program is free software; you can redistribute it and/or modify
// it under the terms of the GNU General Public License, version 2.0, as
// published by the Free Software Foundation.
//
// This program is designed to work with certain software (including
// but not limited to OpenSSL) that is licensed under separate terms, as
// designated in a particular file or component or in included license
// documentation. The authors of MySQL hereby grant you an additional
// permission to link the program and your derivative works with the
// separately licensed software that they have either included with
// the program or referenced in the documentation.
//
// Without limiting anything contained in the foregoing, this file,
// which is part of MySQL Connector/NET, is also subject to the
// Universal FOSS Exception, version 1.0, a copy of which can be found at
// http://oss.oracle.com/licenses/universal-foss-exception.
//
// This program is distributed in the hope that it will be useful, but
// WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License, version 2.0, for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program; if not, write to the Free Software Foundation, Inc.,
// 51 Franklin St, Fifth Floor, Boston, MA 02110-1301  USA

using MySql.Data.Common;
using NUnit.Framework;
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MySql.Data.MySqlClient.Tests
{
  /// <summary>
  /// Cancelling the token a TLS handshake was started with, against a server that never answers it.
  /// No MySQL server is needed.
  /// </summary>
  [TestFixture]
  public class SslCancellationTests
  {
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Test]
    public async Task CancellingAnAsyncHandshakeAbortsItWithoutThrowingFromCancel()
    {
      await AssertCancelsAsync((ssl, stream, connectionString, token) =>
        ssl.StartSSLAsync(stream, Encoding.UTF8, connectionString, token));
    }

    [Test]
    public async Task CancellingASyncHandshakeAbortsItWithoutThrowingFromCancel()
    {
      await AssertCancelsAsync((ssl, stream, connectionString, token) =>
        Task.Run(() => ssl.StartSSL(stream, Encoding.UTF8, connectionString, token)));
    }

    private static async Task AssertCancelsAsync(Func<Ssl, Stream, string, CancellationToken, Task> startHandshake)
    {
      var listener = new TcpListener(IPAddress.Loopback, 0);
      listener.Start();
      try
      {
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using (var client = new TcpClient())
        using (var cancellation = new CancellationTokenSource())
        {
          await client.ConnectAsync(IPAddress.Loopback, port);
          using (var server = await listener.AcceptTcpClientAsync())
          {
            var settings = new MySqlConnectionStringBuilder { Server = "localhost", Port = (uint)port, SslMode = MySqlSslMode.Required };
            var handshake = startHandshake(new Ssl(settings), client.GetStream(), settings.ConnectionString, cancellation.Token);

            // The client hello has arrived, so the handshake is waiting on a server that stays silent.
            var hello = new byte[1];
            Assert.That(await server.GetStream().ReadAsync(hello, 0, 1), Is.EqualTo(1));

            Assert.DoesNotThrow(cancellation.Cancel);

            var finished = await Task.WhenAny(handshake, Task.Delay(Patience));
            Assert.That(finished, Is.SameAs(handshake), "The handshake kept waiting after its token was cancelled.");
            Assert.CatchAsync<OperationCanceledException>(async () => await handshake);
          }
        }
      }
      finally
      {
        listener.Stop();
      }
    }
  }
}
