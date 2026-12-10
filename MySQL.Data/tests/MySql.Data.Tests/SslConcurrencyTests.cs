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
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MySql.Data.MySqlClient.Tests
{
  [TestFixture]
  public class SslConcurrencyTests
  {
    private X509Certificate2 _serverCertificate;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
      _serverCertificate = LoadServerCertificate();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
      _serverCertificate?.Dispose();
    }

    /// <summary>
    /// Reproduces the race in Ssl.StartSSL where one thread removes connectionId from tlsRetry
    /// after AuthenticateAsClient while another thread is between tlsRetry.ContainsKey and tlsRetry[connectionId].
    /// </summary>
    [Test]
    public void StartSSL_ConcurrentFirstConnections_DoesNotThrowKeyNotFoundOrCorruption()
    {
      using var server = new LoopbackTlsServer(_serverCertificate);
      var unexpectedFailures = new ConcurrentBag<Exception>();

      const int iterationsPerWorker = 600;
      const int primaryWorkers = 4;
      const int contendersPerWorker = 4;

      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)server.Port,
        SslMode = MySqlSslMode.Required
      };

      var workerTasks = Enumerable.Range(0, primaryWorkers).Select(workerId => Task.Run(() =>
      {
        string currentConnStr = null;
        int stopContenders = 0;

        // Contenders continuously enter StartSSL on the active connectionString (failing fast at EOF
        // inside AuthenticateAsClient) so they hammer the tlsConnectionRef/tlsRetry lookup right as
        // the primary connection completes AuthenticateAsClient and calls tlsRetry.Remove.
        var contenders = Enumerable.Range(0, contendersPerWorker).Select(_ => Task.Factory.StartNew(() =>
        {
          while (Volatile.Read(ref stopContenders) == 0 && unexpectedFailures.IsEmpty)
          {
            string connStr = Volatile.Read(ref currentConnStr);
            if (connStr == null)
            {
              Thread.SpinWait(20);
              continue;
            }

            try
            {
              var ssl = new Ssl(settings);
              ssl.StartSSL(ImmediateEofStream.Instance, Encoding.UTF8, connStr, CancellationToken.None);
            }
            catch (IOException)
            {
              // Expected from ImmediateEofStream EOF during TLS handshake.
            }
            catch (AuthenticationException)
            {
              // Expected from ImmediateEofStream EOF during TLS handshake on some TFMs.
            }
            catch (Exception ex)
            {
              unexpectedFailures.Add(ex);
            }
          }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        try
        {
          for (int iter = 0; iter < iterationsPerWorker && unexpectedFailures.IsEmpty; iter++)
          {
            string connStr = $"server=127.0.0.1;port={server.Port};uid=root;sslmode=Required;w={workerId};iter_sync={iter}_{Guid.NewGuid():N}";
            Volatile.Write(ref currentConnStr, connStr);

            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, server.Port);
            try
            {
              var ssl = new Ssl(settings);
              var result = ssl.StartSSL(client.GetStream(), Encoding.UTF8, connStr, CancellationToken.None);
              result.Item2.Dispose();
            }
            catch (Exception ex)
            {
              unexpectedFailures.Add(ex);
            }
          }
        }
        finally
        {
          Volatile.Write(ref stopContenders, 1);
          Task.WaitAll(contenders);
        }
      })).ToArray();

      Task.WaitAll(workerTasks);

      Assert.That(unexpectedFailures, Is.Empty, () =>
        $"Encountered {unexpectedFailures.Count} unexpected exception(s); first: {unexpectedFailures.First()}");
    }

    /// <summary>
    /// Reproduces the same race on the asynchronous StartSSLAsync code path.
    /// </summary>
    [Test]
    public async Task StartSSLAsync_ConcurrentFirstConnections_DoesNotThrowKeyNotFoundOrCorruption()
    {
      using var server = new LoopbackTlsServer(_serverCertificate);
      var unexpectedFailures = new ConcurrentBag<Exception>();

      const int iterationsPerWorker = 600;
      const int primaryWorkers = 4;
      const int contendersPerWorker = 4;

      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)server.Port,
        SslMode = MySqlSslMode.Required
      };

      var workerTasks = Enumerable.Range(0, primaryWorkers).Select(workerId => Task.Run(async () =>
      {
        string currentConnStr = null;
        int stopContenders = 0;

        var contenders = Enumerable.Range(0, contendersPerWorker).Select(_ => Task.Factory.StartNew(async () =>
        {
          while (Volatile.Read(ref stopContenders) == 0 && unexpectedFailures.IsEmpty)
          {
            string connStr = Volatile.Read(ref currentConnStr);
            if (connStr == null)
            {
              Thread.SpinWait(20);
              continue;
            }

            try
            {
              var ssl = new Ssl(settings);
              await ssl.StartSSLAsync(ImmediateEofStream.Instance, Encoding.UTF8, connStr, CancellationToken.None).ConfigureAwait(false);
            }
            catch (IOException)
            {
              // Expected from ImmediateEofStream EOF during TLS handshake.
            }
            catch (AuthenticationException)
            {
              // Expected from ImmediateEofStream EOF during TLS handshake on some TFMs.
            }
            catch (Exception ex)
            {
              unexpectedFailures.Add(ex);
            }
          }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()).ToArray();

        try
        {
          for (int iter = 0; iter < iterationsPerWorker && unexpectedFailures.IsEmpty; iter++)
          {
            string connStr = $"server=127.0.0.1;port={server.Port};uid=root;sslmode=Required;w={workerId};iter_async={iter}_{Guid.NewGuid():N}";
            Volatile.Write(ref currentConnStr, connStr);

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, server.Port).ConfigureAwait(false);
            try
            {
              var ssl = new Ssl(settings);
              var result = await ssl.StartSSLAsync(client.GetStream(), Encoding.UTF8, connStr, CancellationToken.None).ConfigureAwait(false);
              result.Item2.Dispose();
            }
            catch (Exception ex)
            {
              unexpectedFailures.Add(ex);
            }
          }
        }
        finally
        {
          Volatile.Write(ref stopContenders, 1);
          await Task.WhenAll(contenders).ConfigureAwait(false);
        }
      })).ToArray();

      await Task.WhenAll(workerTasks).ConfigureAwait(false);

      Assert.That(unexpectedFailures, Is.Empty, () =>
        $"Encountered {unexpectedFailures.Count} unexpected exception(s); first: {unexpectedFailures.First()}");
    }

    /// <summary>
    /// Verifies that setting TlsVersion on one Ssl instance does not mutate global static state
    /// and leak into another connection's negotiated TLS protocol.
    /// </summary>
    [Test]
    public void StartSSL_DifferentTlsVersionSettings_DoNotLeakAcrossConnections()
    {
#if NET5_0_OR_GREATER
      const SslProtocols tls13 = SslProtocols.Tls13;
#else
      const SslProtocols tls13 = (SslProtocols)12288;
#endif
      using var server = new LoopbackTlsServer(_serverCertificate, SslProtocols.Tls12 | tls13);

      // First connection explicitly requests Tls13 (or an empty/different protocol set if Tls13 is available).
      var tls13Settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)server.Port,
        SslMode = MySqlSslMode.Required,
        TlsVersion = "Tls13"
      };

      using (var client1 = new TcpClient())
      {
        client1.Connect(IPAddress.Loopback, server.Port);
        var ssl1 = new Ssl(tls13Settings);
        var res1 = ssl1.StartSSL(client1.GetStream(), Encoding.UTF8, $"tls13_conn_{Guid.NewGuid():N}", CancellationToken.None);
        res1.Item2.Dispose();
      }

      // Second connection does NOT specify TlsVersion (should default to Tls12, NOT inherit Tls13 from static tlsProtocols).
      using var tls12OnlyServer = new LoopbackTlsServer(_serverCertificate, SslProtocols.Tls12);
      var defaultSettings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)tls12OnlyServer.Port,
        SslMode = MySqlSslMode.Required
      };

      using (var client2 = new TcpClient())
      {
        client2.Connect(IPAddress.Loopback, tls12OnlyServer.Port);
        var ssl2 = new Ssl(defaultSettings);
        var res2 = ssl2.StartSSL(client2.GetStream(), Encoding.UTF8, $"default_tls_conn_{Guid.NewGuid():N}", CancellationToken.None);
        var negotiated = ((SslStream)res2.Item2).SslProtocol;
        res2.Item2.Dispose();
        Assert.That(negotiated, Is.EqualTo(SslProtocols.Tls12));
      }
    }

    /// <summary>
    /// Verifies that a pre-cancelled token immediately throws OperationCanceledException before handshake.
    /// </summary>
    [Test]
    public void StartSSL_PreCancelledToken_ThrowsOperationCanceledException()
    {
      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        SslMode = MySqlSslMode.Required
      };

      using var cts = new CancellationTokenSource();
      cts.Cancel();

      var ssl = new Ssl(settings);
      Assert.Throws<OperationCanceledException>(() =>
        ssl.StartSSL(ImmediateEofStream.Instance, Encoding.UTF8, $"precancel_sync_{Guid.NewGuid():N}", cts.Token));
    }

    /// <summary>
    /// Verifies that a pre-cancelled token immediately throws OperationCanceledException on StartSSLAsync.
    /// </summary>
    [Test]
    public void StartSSLAsync_PreCancelledToken_ThrowsOperationCanceledException()
    {
      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        SslMode = MySqlSslMode.Required
      };

      using var cts = new CancellationTokenSource();
      cts.Cancel();

      var ssl = new Ssl(settings);
      Assert.ThrowsAsync<OperationCanceledException>(async () =>
        await ssl.StartSSLAsync(ImmediateEofStream.Instance, Encoding.UTF8, $"precancel_async_{Guid.NewGuid():N}", cts.Token).ConfigureAwait(false));
    }

    /// <summary>
    /// Verifies that subsequent StartSSL calls with the same connection string reuse the cached protocol.
    /// </summary>
    [Test]
    public void StartSSL_RepeatedConnectionsWithSameConnectionString_ReuseCachedProtocol()
    {
      using var server = new LoopbackTlsServer(_serverCertificate, SslProtocols.Tls12);
      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)server.Port,
        SslMode = MySqlSslMode.Required
      };
      string connStr = $"cached_sync_{Guid.NewGuid():N}";

      for (int i = 0; i < 3; i++)
      {
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, server.Port);
        var ssl = new Ssl(settings);
        var result = ssl.StartSSL(client.GetStream(), Encoding.UTF8, connStr, CancellationToken.None);
        try
        {
          Assert.That(result.Item1.SequenceByte, Is.EqualTo(2));
          Assert.That(((SslStream)result.Item2).SslProtocol, Is.EqualTo(SslProtocols.Tls12));
        }
        finally
        {
          result.Item2.Dispose();
        }
      }
    }

    /// <summary>
    /// Verifies that subsequent StartSSLAsync calls with the same connection string reuse the cached protocol.
    /// </summary>
    [Test]
    public async Task StartSSLAsync_RepeatedConnectionsWithSameConnectionString_ReuseCachedProtocol()
    {
      using var server = new LoopbackTlsServer(_serverCertificate, SslProtocols.Tls12);
      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)server.Port,
        SslMode = MySqlSslMode.Required
      };
      string connStr = $"cached_async_{Guid.NewGuid():N}";

      for (int i = 0; i < 3; i++)
      {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port).ConfigureAwait(false);
        var ssl = new Ssl(settings);
        var result = await ssl.StartSSLAsync(client.GetStream(), Encoding.UTF8, connStr, CancellationToken.None).ConfigureAwait(false);
        try
        {
          Assert.That(result.Item1.SequenceByte, Is.EqualTo(2));
          Assert.That(((SslStream)result.Item2).SslProtocol, Is.EqualTo(SslProtocols.Tls12));
        }
        finally
        {
          result.Item2.Dispose();
        }
      }
    }

    /// <summary>
    /// Verifies multi-protocol TlsVersion ("Tls12, Tls13") negotiates cleanly against both TLS 1.2-only
    /// and dual-protocol servers on sync and async paths.
    /// </summary>
    [Test]
    public async Task StartSSL_MultiProtocolTlsVersion_NegotiatesSuccessfully()
    {
#if NET5_0_OR_GREATER
      const SslProtocols tls13 = SslProtocols.Tls13;
#else
      const SslProtocols tls13 = (SslProtocols)12288;
#endif
      using var tls12OnlyServer = new LoopbackTlsServer(_serverCertificate, SslProtocols.Tls12);
      using var dualServer = new LoopbackTlsServer(_serverCertificate, SslProtocols.Tls12 | tls13);

      var tls12Settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)tls12OnlyServer.Port,
        SslMode = MySqlSslMode.Required,
        TlsVersion = "Tls12, Tls13"
      };

      using (var clientSync = new TcpClient())
      {
        clientSync.Connect(IPAddress.Loopback, tls12OnlyServer.Port);
        var res = new Ssl(tls12Settings).StartSSL(clientSync.GetStream(), Encoding.UTF8, $"multi_tls12_sync_{Guid.NewGuid():N}", CancellationToken.None);
        try
        {
          Assert.That(((SslStream)res.Item2).SslProtocol, Is.EqualTo(SslProtocols.Tls12));
        }
        finally
        {
          res.Item2.Dispose();
        }
      }

      using (var clientAsync = new TcpClient())
      {
        await clientAsync.ConnectAsync(IPAddress.Loopback, tls12OnlyServer.Port).ConfigureAwait(false);
        var res = await new Ssl(tls12Settings).StartSSLAsync(clientAsync.GetStream(), Encoding.UTF8, $"multi_tls12_async_{Guid.NewGuid():N}", CancellationToken.None).ConfigureAwait(false);
        try
        {
          Assert.That(((SslStream)res.Item2).SslProtocol, Is.EqualTo(SslProtocols.Tls12));
        }
        finally
        {
          res.Item2.Dispose();
        }
      }

      var dualSettings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)dualServer.Port,
        SslMode = MySqlSslMode.Required,
        TlsVersion = "Tls12, Tls13"
      };

      using (var clientDual = new TcpClient())
      {
        clientDual.Connect(IPAddress.Loopback, dualServer.Port);
        var res = new Ssl(dualSettings).StartSSL(clientDual.GetStream(), Encoding.UTF8, $"multi_dual_sync_{Guid.NewGuid():N}", CancellationToken.None);
        try
        {
          var negotiated = ((SslStream)res.Item2).SslProtocol;
          Assert.That(negotiated == SslProtocols.Tls12 || negotiated == tls13, Is.True, $"Unexpected negotiated protocol: {negotiated}");
        }
        finally
        {
          res.Item2.Dispose();
        }
      }
    }

    /// <summary>
    /// Verifies the catch (AggregateException) retry counter, SslConnectionError threshold,
    /// and tlsConnectionRef cache eviction behavior in StartSSL.
    /// </summary>
    [Test]
    public void StartSSL_AggregateIOException_IncrementsRetryAndEvictsCache()
    {
      using var server = new LoopbackTlsServer(_serverCertificate, SslProtocols.Tls12);
      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)server.Port,
        SslMode = MySqlSslMode.Required
      };

      // 1. Fresh connectionId: retryCount goes 0 -> 1 (IOException), 1 -> 2 (IOException),
      //    then 2 > protocols.Length (1) throws MySqlException(SslConnectionError).
      string retryConnStr = $"retry_sync_{Guid.NewGuid():N}";
      Assert.Throws<IOException>(() =>
        new Ssl(settings).StartSSL(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, retryConnStr, CancellationToken.None));
      Assert.Throws<IOException>(() =>
        new Ssl(settings).StartSSL(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, retryConnStr, CancellationToken.None));
      var mysqlEx = Assert.Throws<MySqlException>(() =>
        new Ssl(settings).StartSSL(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, retryConnStr, CancellationToken.None));
      Assert.That(mysqlEx.Message, Is.EqualTo(Resources.SslConnectionError));

      // 2. Cached connectionId: AggregateException(IOException) evicts tlsConnectionRef and rethrows IOException;
      //    a subsequent connection can re-negotiate and succeed.
      string evictConnStr = $"evict_sync_{Guid.NewGuid():N}";
      using (var client1 = new TcpClient())
      {
        client1.Connect(IPAddress.Loopback, server.Port);
        var res1 = new Ssl(settings).StartSSL(client1.GetStream(), Encoding.UTF8, evictConnStr, CancellationToken.None);
        res1.Item2.Dispose();
      }

      Assert.Throws<IOException>(() =>
        new Ssl(settings).StartSSL(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, evictConnStr, CancellationToken.None));

      using (var client2 = new TcpClient())
      {
        client2.Connect(IPAddress.Loopback, server.Port);
        var res2 = new Ssl(settings).StartSSL(client2.GetStream(), Encoding.UTF8, evictConnStr, CancellationToken.None);
        try
        {
          Assert.That(((SslStream)res2.Item2).SslProtocol, Is.EqualTo(SslProtocols.Tls12));
        }
        finally
        {
          res2.Item2.Dispose();
        }
      }
    }

    /// <summary>
    /// Async counterpart verifying catch (AggregateException) retry counter, SslConnectionError threshold,
    /// and tlsConnectionRef cache eviction behavior in StartSSLAsync.
    /// </summary>
    [Test]
    public async Task StartSSLAsync_AggregateIOException_IncrementsRetryAndEvictsCache()
    {
      using var server = new LoopbackTlsServer(_serverCertificate, SslProtocols.Tls12);
      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        Port = (uint)server.Port,
        SslMode = MySqlSslMode.Required
      };

      string retryConnStr = $"retry_async_{Guid.NewGuid():N}";
      Assert.ThrowsAsync<IOException>(async () =>
        await new Ssl(settings).StartSSLAsync(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, retryConnStr, CancellationToken.None).ConfigureAwait(false));
      Assert.ThrowsAsync<IOException>(async () =>
        await new Ssl(settings).StartSSLAsync(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, retryConnStr, CancellationToken.None).ConfigureAwait(false));
      var mysqlEx = Assert.ThrowsAsync<MySqlException>(async () =>
        await new Ssl(settings).StartSSLAsync(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, retryConnStr, CancellationToken.None).ConfigureAwait(false));
      Assert.That(mysqlEx.Message, Is.EqualTo(Resources.SslConnectionError));

      string evictConnStr = $"evict_async_{Guid.NewGuid():N}";
      using (var client1 = new TcpClient())
      {
        await client1.ConnectAsync(IPAddress.Loopback, server.Port).ConfigureAwait(false);
        var res1 = await new Ssl(settings).StartSSLAsync(client1.GetStream(), Encoding.UTF8, evictConnStr, CancellationToken.None).ConfigureAwait(false);
        res1.Item2.Dispose();
      }

      Assert.ThrowsAsync<IOException>(async () =>
        await new Ssl(settings).StartSSLAsync(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, evictConnStr, CancellationToken.None).ConfigureAwait(false));

      using (var client2 = new TcpClient())
      {
        await client2.ConnectAsync(IPAddress.Loopback, server.Port).ConfigureAwait(false);
        var res2 = await new Ssl(settings).StartSSLAsync(client2.GetStream(), Encoding.UTF8, evictConnStr, CancellationToken.None).ConfigureAwait(false);
        try
        {
          Assert.That(((SslStream)res2.Item2).SslProtocol, Is.EqualTo(SslProtocols.Tls12));
        }
        finally
        {
          res2.Item2.Dispose();
        }
      }
    }

    /// <summary>
    /// Verifies concurrent AggregateException(IOException) failures on the same connectionId
    /// safely update tlsRetry without throwing KeyNotFoundException or corrupting state.
    /// </summary>
    [Test]
    public void StartSSL_ConcurrentAggregateIOExceptions_AreThreadSafe()
    {
      var settings = new MySqlConnectionStringBuilder
      {
        Server = "127.0.0.1",
        SslMode = MySqlSslMode.Required
      };

      var unexpectedFailures = new ConcurrentBag<Exception>();

      for (int round = 0; round < 50 && unexpectedFailures.IsEmpty; round++)
      {
        string connStr = $"concurrent_retry_{round}_{Guid.NewGuid():N}";
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
          try
          {
            new Ssl(settings).StartSSL(ThrowingAggregateIOExceptionStream.Instance, Encoding.UTF8, connStr, CancellationToken.None);
          }
          catch (IOException)
          {
            // Expected before retry threshold is exceeded.
          }
          catch (MySqlException ex) when (ex.Message == Resources.SslConnectionError)
          {
            // Expected once retryCount > protocols.Length.
          }
          catch (Exception ex)
          {
            unexpectedFailures.Add(ex);
          }
        })).ToArray();

        Task.WaitAll(tasks);
      }

      Assert.That(unexpectedFailures, Is.Empty, () =>
        $"Encountered {unexpectedFailures.Count} unexpected exception(s); first: {unexpectedFailures.First()}");
    }

    private static X509Certificate2 LoadServerCertificate()
    {
      string testDir = TestContext.CurrentContext.TestDirectory;
      string certPath = Path.Combine(testDir, "server-cert.pem");
      string keyPath = Path.Combine(testDir, "server-key.pem");

      var certParser = new X509CertificateParser();
      var bcCert = certParser.ReadCertificate(File.ReadAllBytes(certPath));

      AsymmetricKeyParameter privateKey;
      using (var reader = new StreamReader(keyPath))
      {
        var pemObj = new PemReader(reader).ReadObject();
        if (pemObj is AsymmetricCipherKeyPair keyPair)
        {
          privateKey = keyPair.Private;
        }
        else if (pemObj is AsymmetricKeyParameter keyParam)
        {
          privateKey = keyParam;
        }
        else
        {
          throw new InvalidOperationException($"Unsupported PEM key object: {pemObj?.GetType()}");
        }
      }

      var store = new Pkcs12StoreBuilder().Build();
      var certEntry = new X509CertificateEntry(bcCert);
      store.SetKeyEntry("server", new AsymmetricKeyEntry(privateKey), new[] { certEntry });

      using var ms = new MemoryStream();
      store.Save(ms, Array.Empty<char>(), new SecureRandom());
      byte[] pfxBytes = ms.ToArray();

#if NET9_0_OR_GREATER
      return X509CertificateLoader.LoadPkcs12(pfxBytes, string.Empty, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
#else
      return new X509Certificate2(pfxBytes, string.Empty, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
#endif
    }

    /// <summary>
    /// Minimal readable/writable stream that immediately signals EOF on Read, causing SslStream
    /// handshakes to fail fast with IOException right after StartSSL's dictionary lookup.
    /// </summary>
    private sealed class ImmediateEofStream : Stream
    {
      public static readonly ImmediateEofStream Instance = new ImmediateEofStream();

      public override bool CanRead => true;
      public override bool CanSeek => false;
      public override bool CanWrite => true;
      public override long Length => 0;
      public override long Position { get => 0; set { } }
      public override void Flush() { }
      public override int Read(byte[] buffer, int offset, int count) => 0;
      public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(0);
#if NET5_0_OR_GREATER
      public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new ValueTask<int>(0);
      public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => default;
#endif
      public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
      public override void SetLength(long value) => throw new NotSupportedException();
      public override void Write(byte[] buffer, int offset, int count) { }
      public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// Stream that throws AggregateException(IOException) on Read/Write to exercise
    /// Ssl.StartSSL / StartSSLAsync retry counter and cache eviction logic.
    /// </summary>
    private sealed class ThrowingAggregateIOExceptionStream : Stream
    {
      public static readonly ThrowingAggregateIOExceptionStream Instance = new ThrowingAggregateIOExceptionStream();

      private static AggregateException CreateException() =>
        new AggregateException("Simulated TLS handshake failure.", new IOException("Simulated TLS I/O failure."));

      public override bool CanRead => true;
      public override bool CanSeek => false;
      public override bool CanWrite => true;
      public override long Length => 0;
      public override long Position { get => 0; set { } }
      public override void Flush() { }
      public override int Read(byte[] buffer, int offset, int count) => throw CreateException();
      public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw CreateException();
#if NET5_0_OR_GREATER
      public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw CreateException();
      public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw CreateException();
#endif
      public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
      public override void SetLength(long value) => throw new NotSupportedException();
      public override void Write(byte[] buffer, int offset, int count) => throw CreateException();
      public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw CreateException();
    }

    private sealed class LoopbackTlsServer : IDisposable
    {
      private readonly TcpListener _listener;
      private readonly X509Certificate2 _certificate;
      private readonly SslProtocols _protocols;
      private readonly CancellationTokenSource _cts = new CancellationTokenSource();
      private readonly Task _acceptLoop;

      public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

      public LoopbackTlsServer(X509Certificate2 certificate, SslProtocols protocols = SslProtocols.Tls12)
      {
        _certificate = certificate;
        _protocols = protocols;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(128);
        _acceptLoop = Task.Run(AcceptLoopAsync);
      }

      private async Task AcceptLoopAsync()
      {
        while (!_cts.IsCancellationRequested)
        {
          TcpClient client;
          try
          {
            client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
          }
          catch
          {
            break;
          }

          _ = Task.Run(async () =>
          {
            using (client)
            using (var sslStream = new SslStream(client.GetStream(), false))
            {
              try
              {
                await sslStream.AuthenticateAsServerAsync(_certificate, false, _protocols, false).ConfigureAwait(false);
                // Keep stream open briefly until client closes after handshake completes.
                var buf = new byte[1];
                await sslStream.ReadAsync(buf, 0, 1, _cts.Token).ConfigureAwait(false);
              }
              catch
              {
                // Expected when client disposes right after handshake.
              }
            }
          });
        }
      }

      public void Dispose()
      {
        _cts.Cancel();
        _listener.Stop();
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
      }
    }
  }
}
