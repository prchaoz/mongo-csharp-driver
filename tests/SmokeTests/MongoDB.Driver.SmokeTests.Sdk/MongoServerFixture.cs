/* Copyright 2010-present MongoDB Inc.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 * http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Testcontainers.MongoDb;
using Xunit;

namespace MongoDB.Driver.SmokeTests.Sdk
{
    public enum MongoServerSource
    {
        Environment,
        Local,
        Container
    }

    /// <summary>
    /// Assembly fixture that decides where the MongoDB server used by the smoke tests comes from.
    /// The checks run once at assembly start (<see cref="InitializeAsync"/>), in priority order:
    /// the MONGODB_URI / MONGO_URI environment variable, then a local instance listening on 127.0.0.1:27017,
    /// then a Testcontainers MongoDB container. The container is started lazily on the first
    /// <see cref="ConnectionString"/> access, so tests that do not need a server never start one.
    /// </summary>
    public sealed class MongoServerFixture : IAsyncLifetime
    {
        private const string LocalConnectionString = "mongodb://localhost:27017";
        private const int LocalPort = 27017;

        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private Lazy<Task<string>> _connectionString;
        private MongoDbContainer _container;

        public MongoServerSource Source { get; private set; }

        public Task<string> GetConnectionStringAsync() => _connectionString.Value;

        public Task InitializeAsync()
        {
            var environmentUri = Environment.GetEnvironmentVariable("MONGODB_URI") ?? Environment.GetEnvironmentVariable("MONGO_URI");
            if (!string.IsNullOrEmpty(environmentUri))
            {
                Source = MongoServerSource.Environment;
                _connectionString = new Lazy<Task<string>>(() => Task.FromResult(environmentUri));
            }
            else if (IsLocalPortInUse(LocalPort))
            {
                Source = MongoServerSource.Local;
                _connectionString = new Lazy<Task<string>>(() => Task.FromResult(LocalConnectionString));
            }
            else
            {
                Source = MongoServerSource.Container;
                _connectionString = new Lazy<Task<string>>(StartContainerAsync);
            }

            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            // Abort a container start that is still in flight (e.g. an image pull).
            _cts.Cancel();

            if (_connectionString != null && _connectionString.IsValueCreated)
            {
                try
                {
                    await _connectionString.Value;
                }
                catch (Exception)
                {
                    // The start failed or was cancelled; the container is still cleaned up below.
                }
            }

            if (_container != null)
            {
                // Neither call gets the cancelled token: cleanup must always run. Both talk to the Docker API
                // and can throw (daemon gone, container removed externally), and neither failure should
                // prevent the other call or fail the assembly teardown.
                try
                {
                    await _container.StopAsync();
                }
                catch (Exception)
                {
                    // best effort
                }

                try
                {
                    await _container.DisposeAsync();
                }
                catch (Exception)
                {
                    // best effort
                }
            }

            _cts.Dispose();
        }

        private async Task<string> StartContainerAsync()
        {
            _container = new MongoDbBuilder().Build();
            _cts.CancelAfter(MongoDB.TestHelpers.XunitExtensions.XunitExtensionsConstants.DefaultTestTimeout);
            await _container.StartAsync(_cts.Token).ConfigureAwait(false);
            return _container.GetConnectionString();
        }

        private static bool IsLocalPortInUse(int port)
        {
            // Probe whether the port is available to bind: a failed bind means something (a local mongod) already listens there.
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                return false;
            }
            catch (SocketException)
            {
                return true;
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
