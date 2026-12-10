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
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Driver.Authentication.AWS;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Configuration;
using MongoDB.Driver.Core.Servers;
using MongoDB.Driver.Encryption;
using MongoDB.Driver.TestHelpers.Containers;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace MongoDB.Driver
{
    /// <summary>
    /// Assembly fixture that decides where the MongoDB deployment used by the tests comes from and owns its lifetime.
    /// The source is decided once at assembly start (<see cref="InitializeAsync"/>), in priority order:
    /// the MONGODB_URI / MONGO_URI environment variable, then a local instance listening on 127.0.0.1:27017,
    /// then a deployment started through Testcontainers (its layout is selected by MONGODB_CONTAINER_TOPOLOGY).
    /// Nothing is connected to or started until a test asks for a server, so tests that do not need one never start a container.
    /// </summary>
    public sealed class MongoServerFixture : IAsyncLifetime
    {
        private readonly IMessageSink _messageSink;
        private const string ContainerImageVariable = "MONGODB_CONTAINER_IMAGE";
        private const string ContainerTopologyVariable = "MONGODB_CONTAINER_TOPOLOGY";
        private const string LocalConnectionString = "mongodb://localhost";
        private const string LocalConnectionStringWithMultipleShardRouters = "mongodb://localhost,localhost:27018";
        private const int LocalPort = 27017;

        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<string, Lazy<DriverTestEnvironment>> _environments = new();
        private Lazy<Task<MongoContainerDeployment>> _deployment;
        private Lazy<Task<MongoTestServer>> _server;
        private Lazy<Task<MongoTestServer>> _serverWithMultipleShardRouters;

        public MongoServerFixture(IMessageSink messageSink)
        {
            _messageSink = messageSink;
        }

        /// <summary>
        /// Gets the default collection namespace of the tests. Does not need a server.
        /// </summary>
        public CollectionNamespace CollectionNamespace { get; private set; }

        /// <summary>
        /// Gets the default database namespace of the tests. Does not need a server.
        /// </summary>
        public DatabaseNamespace DatabaseNamespace { get; private set; }

        public MongoServerSource Source { get; private set; }

        public Task InitializeAsync()
        {
            // the extensions can only be registered once per process, and this fixture exists once per test assembly
            MongoClientSettings.Extensions.AddAWSAuthentication();
            MongoClientSettings.Extensions.AddAutoEncryption();

            var environmentUrl = Environment.GetEnvironmentVariable("MONGODB_URI") ?? Environment.GetEnvironmentVariable("MONGO_URI");
            if (!string.IsNullOrEmpty(environmentUrl))
            {
                _messageSink.OnMessage(new DiagnosticMessage($"Using environment MongoDB URI: {environmentUrl}"));
                Source = MongoServerSource.Environment;
                var multipleShardRoutersUrl = Environment.GetEnvironmentVariable("MONGODB_URI_WITH_MULTIPLE_MONGOSES") ?? LocalConnectionStringWithMultipleShardRouters;
                _server = new Lazy<Task<MongoTestServer>>(() => ResolveExistingServerAsync(environmentUrl));
                _serverWithMultipleShardRouters = new Lazy<Task<MongoTestServer>>(() => ResolveExistingServerWithMultipleShardRoutersAsync(multipleShardRoutersUrl));
            }
            else if (IsLocalPortInUse(LocalPort))
            {
                _messageSink.OnMessage(new DiagnosticMessage($"Using local MongoDB instance on port {LocalPort}"));
                Source = MongoServerSource.Local;
                _server = new Lazy<Task<MongoTestServer>>(() => ResolveExistingServerAsync(LocalConnectionString));
                var multipleShardRoutersUrl = Environment.GetEnvironmentVariable("MONGODB_URI_WITH_MULTIPLE_MONGOSES") ?? LocalConnectionStringWithMultipleShardRouters;
                _serverWithMultipleShardRouters = new Lazy<Task<MongoTestServer>>(() => ResolveExistingServerWithMultipleShardRoutersAsync(multipleShardRoutersUrl));
            }
            else
            {
                _messageSink.OnMessage(new DiagnosticMessage("Using MongoDB container"));
                Source = MongoServerSource.Container;
                _deployment = new Lazy<Task<MongoContainerDeployment>>(StartDeploymentAsync);
                _server = new Lazy<Task<MongoTestServer>>(async () =>
                {
                    var deployment = await _deployment.Value.ConfigureAwait(false);
                    return new MongoTestServer(deployment.Url, MongoServerSource.Container, deployment.Topology);
                });
                _serverWithMultipleShardRouters = new Lazy<Task<MongoTestServer>>(async () =>
                {
                    var deployment = await _deployment.Value.ConfigureAwait(false);
                    if (deployment.Topology != MongoServerTopology.ShardedCluster && deployment.Topology != MongoServerTopology.LoadBalanced)
                    {
                        return await GetServerAsync().ConfigureAwait(false);
                    }

                    return new MongoTestServer(deployment.UrlWithMultipleShardRouters, MongoServerSource.Container, deployment.Topology);
                });
            }

            DatabaseNamespace = DriverTestEnvironment.CreateDatabaseNamespace(Source == MongoServerSource.Environment ? environmentUrl : null);
            CollectionNamespace = new CollectionNamespace(DatabaseNamespace, "testcollection");

            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            // Abort a deployment start that is still in flight (e.g. an image pull).
            _cts.Cancel();

            foreach (var environment in _environments.Values)
            {
                if (environment.IsValueCreated)
                {
                    try
                    {
                        environment.Value.Dispose();
                    }
                    catch (Exception)
                    {
                        // best effort
                    }
                }
            }

            if (_deployment != null && _deployment.IsValueCreated)
            {
                try
                {
                    var deployment = await _deployment.Value.ConfigureAwait(false);
                    await deployment.StopAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The start failed or was cancelled; the deployment has already removed its containers.
                }
            }

            _cts.Dispose();
        }

        // The namespace helpers only compute names, so they are available without a server.
        public CollectionNamespace GetCollectionNamespaceForTestClass(Type testClassType) =>
            DriverTestEnvironment.GetCollectionNamespaceForTestClass(DatabaseNamespace, testClassType);

        public CollectionNamespace GetCollectionNamespaceForTestMethod(string className, string methodName) =>
            DriverTestEnvironment.GetCollectionNamespaceForTestMethod(DatabaseNamespace, className, methodName);

        public DatabaseNamespace GetDatabaseNamespaceForTestClass(Type testClassType) =>
            DriverTestEnvironment.GetDatabaseNamespaceForTestClass(DatabaseNamespace, testClassType);

        /// <summary>
        /// Gets the environment (shared client, cluster and server facts) for a server, creating it on first use.
        /// xUnit creates a test class instance per test, so the environments are kept here for the whole assembly.
        /// </summary>
        public Task<DriverTestEnvironment> GetEnvironmentAsync(MongoTestServer server)
        {
            var environment = _environments.GetOrAdd(
                server.Url,
                _ => new Lazy<DriverTestEnvironment>(() => new DriverTestEnvironment(server, DatabaseNamespace), isThreadSafe: true));
            return Task.FromResult(environment.Value);
        }

        /// <summary>
        /// Gets the environment of the default server.
        /// </summary>
        public async Task<DriverTestEnvironment> GetEnvironmentAsync()
        {
            var server = await GetServerAsync().ConfigureAwait(false);
            return await GetEnvironmentAsync(server).ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the environment of the server whose url reaches all routers of a sharded or load balanced deployment.
        /// </summary>
        public async Task<DriverTestEnvironment> GetEnvironmentWithMultipleShardRoutersAsync()
        {
            var server = await GetServerWithMultipleShardRoutersAsync().ConfigureAwait(false);
            return await GetEnvironmentAsync(server).ConfigureAwait(false);
        }

        /// <summary>
        /// Gets a load balanced server, or skips the test when the deployment is not load balanced.
        /// </summary>
        /// <param name="multipleMongoses">Whether the load balancer must be backed by more than one router.</param>
        public async Task<MongoTestServer> GetLoadBalancedServerAsync(bool multipleMongoses = false)
        {
            switch (Source)
            {
                case MongoServerSource.Environment:
                    // the Evergreen scripts export these variables (and point MONGODB_URI at the load balancer) only for the load balancer tasks
                    foreach (var variable in new[] { "SINGLE_MONGOS_LB_URI", "MULTI_MONGOS_LB_URI" })
                    {
                        if (Environment.GetEnvironmentVariable(variable) == null)
                        {
                            throw new SkipException($"Test skipped because environment variable '{variable}' is not set.");
                        }
                    }
                    break;
                case MongoServerSource.Container:
                    break;
                default:
                    throw new SkipException("Test skipped because the local server is not load balanced.");
            }

            var server = await (multipleMongoses ? GetServerWithMultipleShardRoutersAsync() : GetServerAsync()).ConfigureAwait(false);
            if (server.Topology != MongoServerTopology.LoadBalanced)
            {
                throw new SkipException($"Test skipped because the deployment is {server.Topology} and not load balanced.");
            }

            return server;
        }

        /// <summary>
        /// Gets the default server. The first call connects to the existing server to find out its topology,
        /// or starts the container deployment.
        /// </summary>
        public Task<MongoTestServer> GetServerAsync()
        {
            SkipIfServerTestsAreDisabled();
            return _server.Value;
        }

        /// <summary>
        /// Gets the server whose url reaches all routers of a sharded or load balanced deployment.
        /// The same as <see cref="GetServerAsync"/> for the other topologies.
        /// </summary>
        public Task<MongoTestServer> GetServerWithMultipleShardRoutersAsync()
        {
            SkipIfServerTestsAreDisabled();
            return _serverWithMultipleShardRouters.Value;
        }

        private async Task<MongoTestServer> ResolveExistingServerAsync(string url)
        {
            var topology = await ResolveTopologyAsync(url).ConfigureAwait(false);
            return new MongoTestServer(url, Source, topology);
        }

        private async Task<MongoTestServer> ResolveExistingServerWithMultipleShardRoutersAsync(string url)
        {
            var server = await GetServerAsync().ConfigureAwait(false);
            if (server.Topology != MongoServerTopology.ShardedCluster && server.Topology != MongoServerTopology.LoadBalanced)
            {
                return server;
            }

            return new MongoTestServer(url, Source, server.Topology);
        }

        private async Task<MongoContainerDeployment> StartDeploymentAsync()
        {
            var deployment = new MongoContainerDeployment(GetContainerTopology(), Environment.GetEnvironmentVariable(ContainerImageVariable));
            await deployment.StartAsync(_cts.Token).ConfigureAwait(false);
            return deployment;
        }

        private static void SkipIfServerTestsAreDisabled()
        {
            // the same switch RequireServer honors; checked here because tests ask for a server before they can call RequireServer
            if (Environment.GetEnvironmentVariable("SKIPTESTSTHATREQUIRESERVER") != null)
            {
                throw new SkipException("Test skipped because it requires a server.");
            }
        }

        private static MongoServerTopology GetContainerTopology()
        {
            var value = Environment.GetEnvironmentVariable(ContainerTopologyVariable);
            switch (value)
            {
                case null:
                case "":
                case "replica_set":
                    return MongoServerTopology.ReplicaSet;
                case "standalone":
                    return MongoServerTopology.Standalone;
                case "sharded_cluster":
                    return MongoServerTopology.ShardedCluster;
                case "load_balanced":
                    return MongoServerTopology.LoadBalanced;
                default:
                    throw new ArgumentException($"{ContainerTopologyVariable} \"{value}\" is not supported. Use standalone, replica_set, sharded_cluster or load_balanced.");
            }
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

        private static Task<MongoServerTopology> ResolveTopologyAsync(string url)
        {
            var connectionString = new ConnectionString(url);
            if (connectionString.LoadBalanced)
            {
                return Task.FromResult(MongoServerTopology.LoadBalanced);
            }

            // Server monitoring is enough to learn the topology, and waiting for it blocks, hence the thread pool.
            return Task.Run(() =>
            {
                var builder = new ClusterBuilder().ConfigureWithConnectionString(connectionString, DriverTestEnvironment.GetServerApi());
                builder = DriverTestEnvironment.ConfigureX509(builder, connectionString);
                using (var cluster = builder.BuildClusterInternal())
                {
                    cluster.Initialize();
                    // give the server as long to show up as the test clusters do before asking for the cluster type
                    SpinWait.SpinUntil(
                        () => cluster.Description.Type != ClusterType.Unknown || cluster.Description.Servers.Any(s => s.Type != ServerType.Unknown),
                        DriverTestEnvironment.GetDefaultServerSelectionTimeout());
                    var clusterType = DriverTestEnvironment.GetActualClusterType(cluster);
                    switch (clusterType)
                    {
                        case ClusterType.Standalone: return MongoServerTopology.Standalone;
                        case ClusterType.ReplicaSet: return MongoServerTopology.ReplicaSet;
                        case ClusterType.Sharded: return MongoServerTopology.ShardedCluster;
                        case ClusterType.LoadBalanced: return MongoServerTopology.LoadBalanced;
                        default: throw new InvalidOperationException($"Unsupported cluster type {clusterType} of {url}.");
                    }
                }
            });
        }
    }
}
