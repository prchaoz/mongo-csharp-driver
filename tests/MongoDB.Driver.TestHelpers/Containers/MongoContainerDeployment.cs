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
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MongoDB.Bson;

namespace MongoDB.Driver.TestHelpers.Containers
{
    /// <summary>
    /// A MongoDB deployment started through Testcontainers. The layouts mirror the mongo-orchestration configs
    /// that Evergreen uses (servers/basic, replica_sets/basic, sharded_clusters/basic and basic-load-balancer),
    /// with every process in its own container.
    /// All containers of a deployment share the network namespace of the first one, and every process listens
    /// on its own free host port that is published 1:1. Members can therefore advertise localhost:port, which is
    /// valid both between the containers and from the test process.
    /// </summary>
    public sealed class MongoContainerDeployment
    {
        public const string DefaultImage = "mongo:latest";
        public const string DefaultLoadBalancerImage = "haproxy:lts";

        private const string ConfigReplicaSetName = "config";
        private const int OpenFilesLimit = 64000; // the value recommended by the MongoDB production notes
        private const string ReplicaSetName = "repl0";
        private const string ShardReplicaSetName = "sh01";
        private static readonly TimeSpan __readinessTimeout = TimeSpan.FromMinutes(2);

        private readonly List<IContainer> _containers = new List<IContainer>();
        private readonly string _image;
        private readonly string _loadBalancerImage;
        private IContainer _owner;
        private int[] _publishedPorts;

        public MongoContainerDeployment(MongoServerTopology topology, string image = null, string loadBalancerImage = null)
        {
            Topology = topology;
            _image = string.IsNullOrEmpty(image) ? DefaultImage : image;
            _loadBalancerImage = string.IsNullOrEmpty(loadBalancerImage) ? DefaultLoadBalancerImage : loadBalancerImage;
        }

        public MongoServerTopology Topology { get; }

        /// <summary>
        /// Gets the connection string of the deployment. For a sharded cluster it lists a single router,
        /// for a load balanced deployment it is the load balancer frontend backed by a single router.
        /// Available once <see cref="StartAsync"/> has completed.
        /// </summary>
        public string Url { get; private set; }

        /// <summary>
        /// Gets the connection string that reaches all routers of a sharded or load balanced deployment.
        /// The same as <see cref="Url"/> for the other topologies.
        /// </summary>
        public string UrlWithMultipleShardRouters { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (_containers.Count > 0)
            {
                throw new InvalidOperationException("The deployment has already been started.");
            }

            try
            {
                switch (Topology)
                {
                    case MongoServerTopology.Standalone:
                        await StartStandaloneAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case MongoServerTopology.ReplicaSet:
                        await StartReplicaSetAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case MongoServerTopology.ShardedCluster:
                        await StartShardedClusterAsync(loadBalanced: false, cancellationToken).ConfigureAwait(false);
                        break;
                    case MongoServerTopology.LoadBalanced:
                        await StartShardedClusterAsync(loadBalanced: true, cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(Topology), Topology, "Unsupported topology.");
                }
            }
            catch
            {
                // a start that failed or was cancelled part-way must not leave the already started containers behind
                await StopAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async Task StopAsync()
        {
            // The owner of the network namespace goes last. The containers are removed without a graceful stop:
            // their data is disposable and a graceful stop takes many seconds per container.
            // The call talks to the Docker API and can throw (daemon gone, container removed externally);
            // no failure should prevent the remaining containers from being cleaned up.
            for (var i = _containers.Count - 1; i >= 0; i--)
            {
                var container = _containers[i];
                try
                {
                    await container.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // best effort
                }
            }

            _containers.Clear();
            _owner = null;
            _publishedPorts = null;
            Url = null;
            UrlWithMultipleShardRouters = null;
        }

        private async Task StartStandaloneAsync(CancellationToken cancellationToken)
        {
            var ports = GetFreePorts(1);
            _publishedPorts = ports;

            await StartMongoProcessAsync(cancellationToken, "mongod", "--port", ports[0].ToString()).ConfigureAwait(false);

            Url = UrlWithMultipleShardRouters = $"mongodb://localhost:{ports[0]}";
        }

        private async Task StartReplicaSetAsync(CancellationToken cancellationToken)
        {
            // replica_sets/basic.json: two data bearing members and an arbiter.
            // Any data bearing member can win the election, so readiness only requires that a primary exists.
            var ports = GetFreePorts(3);
            _publishedPorts = ports;

            IContainer first = null;
            foreach (var port in ports)
            {
                var container = await StartMongoProcessAsync(cancellationToken, "mongod", "--replSet", ReplicaSetName, "--port", port.ToString()).ConfigureAwait(false);
                first = first ?? container;
            }

            var members = $"{{ _id : 0, host : 'localhost:{ports[0]}' }}, {{ _id : 1, host : 'localhost:{ports[1]}' }}, {{ _id : 2, host : 'localhost:{ports[2]}', arbiterOnly : true }}";
            await EvalAsync(first, ports[0], $"rs.initiate({{ _id : '{ReplicaSetName}', members : [{members}] }})", cancellationToken).ConfigureAwait(false);
            await WaitUntilAsync(
                first,
                ports[0],
                "rs.status().members.filter(m => m.stateStr == 'PRIMARY' || m.stateStr == 'SECONDARY' || m.stateStr == 'ARBITER').length == 3 && rs.status().members.some(m => m.stateStr == 'PRIMARY')",
                cancellationToken).ConfigureAwait(false);

            Url = UrlWithMultipleShardRouters = $"mongodb://localhost:{ports[0]},localhost:{ports[1]}/?replicaSet={ReplicaSetName}";
        }

        private async Task StartShardedClusterAsync(bool loadBalanced, CancellationToken cancellationToken)
        {
            // sharded_clusters/basic.json: one shard that is a three member replica set, and two routers.
            // sharded_clusters/basic-load-balancer.json additionally sets loadBalancerPort on both routers.
            var ports = GetFreePorts(loadBalanced ? 10 : 6);
            _publishedPorts = ports;
            var configPort = ports[0];
            var shardPorts = new[] { ports[1], ports[2], ports[3] };
            var routerPorts = new[] { ports[4], ports[5] };

            var configServer = await StartMongoProcessAsync(cancellationToken, "mongod", "--configsvr", "--replSet", ConfigReplicaSetName, "--port", configPort.ToString()).ConfigureAwait(false);
            await EvalAsync(
                configServer,
                configPort,
                $"rs.initiate({{ _id : '{ConfigReplicaSetName}', configsvr : true, members : [{{ _id : 0, host : 'localhost:{configPort}' }}] }})",
                cancellationToken).ConfigureAwait(false);
            await WaitUntilAsync(configServer, configPort, "db.hello().isWritablePrimary", cancellationToken).ConfigureAwait(false);

            IContainer firstShardMember = null;
            foreach (var port in shardPorts)
            {
                var container = await StartMongoProcessAsync(cancellationToken, "mongod", "--shardsvr", "--replSet", ShardReplicaSetName, "--port", port.ToString()).ConfigureAwait(false);
                firstShardMember = firstShardMember ?? container;
            }

            var shardMembers = string.Join(", ", shardPorts.Select((port, index) => $"{{ _id : {index}, host : 'localhost:{port}' }}"));
            await EvalAsync(firstShardMember, shardPorts[0], $"rs.initiate({{ _id : '{ShardReplicaSetName}', members : [{shardMembers}] }})", cancellationToken).ConfigureAwait(false);
            await WaitUntilAsync(
                firstShardMember,
                shardPorts[0],
                "rs.status().members.filter(m => m.stateStr == 'PRIMARY' || m.stateStr == 'SECONDARY').length == 3 && rs.status().members.some(m => m.stateStr == 'PRIMARY')",
                cancellationToken).ConfigureAwait(false);

            IContainer firstRouter = null;
            for (var i = 0; i < routerPorts.Length; i++)
            {
                var command = new List<string> { "mongos", "--configdb", $"{ConfigReplicaSetName}/localhost:{configPort}", "--port", routerPorts[i].ToString() };
                if (loadBalanced)
                {
                    command.Add("--setParameter");
                    command.Add($"loadBalancerPort={ports[6 + i]}");
                }

                var container = await StartMongoProcessAsync(cancellationToken, command.ToArray()).ConfigureAwait(false);
                firstRouter = firstRouter ?? container;
            }

            var shardHosts = string.Join(",", shardPorts.Select(port => $"localhost:{port}"));
            await EvalAsync(firstRouter, routerPorts[0], $"sh.addShard('{ShardReplicaSetName}/{shardHosts}')", cancellationToken).ConfigureAwait(false);
            // the tests count the routers through config.mongos, which every router updates on its own schedule
            await WaitUntilAsync(firstRouter, routerPorts[0], "db.getSiblingDB('config').mongos.countDocuments({}) == 2", cancellationToken).ConfigureAwait(false);

            if (loadBalanced)
            {
                var frontendPorts = new[] { ports[8], ports[9] };
                await StartLoadBalancerAsync(frontendPorts, new[] { ports[6], ports[7] }, cancellationToken).ConfigureAwait(false);

                Url = $"mongodb://localhost:{frontendPorts[0]}/?loadBalanced=true";
                UrlWithMultipleShardRouters = $"mongodb://localhost:{frontendPorts[1]}/?loadBalanced=true";
            }
            else
            {
                Url = $"mongodb://localhost:{routerPorts[0]}";
                UrlWithMultipleShardRouters = $"mongodb://localhost:{routerPorts[0]},localhost:{routerPorts[1]}";
            }
        }

        private async Task StartLoadBalancerAsync(int[] frontendPorts, int[] routerLoadBalancerPorts, CancellationToken cancellationToken)
        {
            // The same configuration as drivers-evergreen-tools/.evergreen/run-load-balancer.sh:
            // the first frontend is backed by one router, the second one by both.
            var configuration = new StringBuilder()
                .Append("global\n")
                .Append("    maxconn 4096\n")
                .Append("defaults\n")
                .Append("    mode tcp\n")
                .Append("    timeout connect 10s\n")
                .Append("    timeout client 30m\n")
                .Append("    timeout server 30m\n")
                .Append("frontend mongos_frontend\n")
                .Append($"    bind *:{frontendPorts[0]}\n")
                .Append("    use_backend mongos_backend\n")
                .Append("frontend mongoses_frontend\n")
                .Append($"    bind *:{frontendPorts[1]}\n")
                .Append("    use_backend mongoses_backend\n")
                .Append("backend mongos_backend\n")
                .Append($"    server mongos 127.0.0.1:{routerLoadBalancerPorts[0]} check send-proxy-v2\n")
                .Append("backend mongoses_backend\n")
                .Append($"    server mongos_one 127.0.0.1:{routerLoadBalancerPorts[0]} check send-proxy-v2\n")
                .Append($"    server mongos_two 127.0.0.1:{routerLoadBalancerPorts[1]} check send-proxy-v2\n")
                .ToString();

            var builder = new ContainerBuilder()
                .WithImage(_loadBalancerImage)
                .WithResourceMapping(Encoding.ASCII.GetBytes(configuration), "/usr/local/etc/haproxy/haproxy.cfg")
                .WithCreateParameterModifier(parameters => parameters.HostConfig.NetworkMode = $"container:{_owner.Id}");

            var container = builder.Build();
            _containers.Add(container);
            await container.StartAsync(cancellationToken).ConfigureAwait(false);

            // A published port accepts connections before the load balancer listens on it and before its backends
            // are up, so only a command that went through every frontend proves that the deployment is usable.
            await WaitUntilAsync(
                async () =>
                {
                    foreach (var frontendPort in frontendPorts)
                    {
                        if (!await CanPingAsync($"mongodb://localhost:{frontendPort}/?loadBalanced=true", cancellationToken).ConfigureAwait(false))
                        {
                            return false;
                        }
                    }

                    return true;
                },
                "the load balancer frontends to route commands",
                cancellationToken).ConfigureAwait(false);
        }

        private static async Task<bool> CanPingAsync(string url, CancellationToken cancellationToken)
        {
            try
            {
                var settings = MongoClientSettings.FromConnectionString(url);
                // the probe must not leave a cluster for a deployment that is about to go away in the cluster registry
                settings.ClusterSource = DisposingClusterSource.Instance;
                using (var client = new MongoClient(settings))
                {
                    await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                return true;
            }
            catch (MongoException)
            {
                return false;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private async Task<IContainer> StartMongoProcessAsync(CancellationToken cancellationToken, params string[] command)
        {
            // enableTestCommands is required by the fail points; mongo-orchestration sets it by default as well
            var fullCommand = command.Concat(new[] { "--bind_ip_all", "--setParameter", "enableTestCommands=1" }).ToList();
            if (command[0] == "mongod")
            {
                // By default every mongod sizes its cache from the memory of the whole Docker host, so the members of
                // a deployment together overcommit a small Docker VM and the kernel kills one of them. The default cap
                // is safe for a 2 GB VM, but too small for the largest transactions of the suite (bulk writes of
                // documents close to maxBsonObjectSize fail with "transaction is too large"), so it can be raised.
                fullCommand.Add("--wiredTigerCacheSizeGB");
                fullCommand.Add(Environment.GetEnvironmentVariable("MONGODB_CONTAINER_CACHE_SIZE_GB") ?? "0.25");
            }
            var port = int.Parse(command[Array.IndexOf(command, "--port") + 1]);

            var builder = new ContainerBuilder()
                .WithImage(_image)
                .WithCommand(fullCommand.ToArray())
                // the default limit of a container can be as low as 1024 open files, which a mongod under test load exceeds
                .WithCreateParameterModifier(parameters => parameters.HostConfig.Ulimits = new List<Ulimit> { new Ulimit { Name = "nofile", Soft = OpenFilesLimit, Hard = OpenFilesLimit } });

            if (_owner == null)
            {
                // the first container owns the network namespace and publishes the ports of the whole deployment
                foreach (var publishedPort in _publishedPorts)
                {
                    builder = builder.WithPortBinding(publishedPort, publishedPort);
                }
            }
            else
            {
                builder = builder.WithCreateParameterModifier(parameters => parameters.HostConfig.NetworkMode = $"container:{_owner.Id}");
            }

            var container = builder.Build();
            _containers.Add(container);
            await container.StartAsync(cancellationToken).ConfigureAwait(false);
            _owner = _owner ?? container;

            await WaitUntilAsync(container, port, "db.adminCommand({ ping : 1 }).ok == 1", cancellationToken).ConfigureAwait(false);
            return container;
        }

        private static async Task<string> EvalAsync(IContainer container, int port, string script, CancellationToken cancellationToken)
        {
            var result = await container.ExecAsync(new[] { "mongosh", "--port", port.ToString(), "--quiet", "--eval", script }, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"mongosh failed with exit code {result.ExitCode} evaluating \"{script}\" on port {port}: {result.Stderr} {result.Stdout}");
            }

            return result.Stdout;
        }

        private static Task WaitUntilAsync(IContainer container, int port, string condition, CancellationToken cancellationToken)
        {
            return WaitUntilAsync(
                async () =>
                {
                    var result = await container.ExecAsync(new[] { "mongosh", "--port", port.ToString(), "--quiet", "--eval", $"print(({condition}) ? 'ready' : 'waiting')" }, cancellationToken).ConfigureAwait(false);
                    return result.ExitCode == 0 && result.Stdout.Contains("ready");
                },
                $"\"{condition}\" on port {port}",
                cancellationToken);
        }

        private static async Task WaitUntilAsync(Func<Task<bool>> condition, string description, CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            while (!await condition().ConfigureAwait(false))
            {
                if (stopwatch.Elapsed > __readinessTimeout)
                {
                    throw new TimeoutException($"Timed out after {__readinessTimeout} waiting for {description}.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }

        private static int[] GetFreePorts(int count)
        {
            // all listeners stay open until every port is known, so the same port cannot be handed out twice
            var listeners = new List<TcpListener>();
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    listeners.Add(listener);
                }

                return listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
            }
            finally
            {
                foreach (var listener in listeners)
                {
                    listener.Stop();
                }
            }
        }
    }
}
