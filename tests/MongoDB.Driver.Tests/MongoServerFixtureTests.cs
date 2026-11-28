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

using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Misc;
using Xunit;

namespace MongoDB.Driver.Tests
{
    [Trait("Category", "Integration")]
    public class MongoServerFixtureTests : IAsyncLifetime
    {
        private readonly MongoServerFixture _fixture;
        private DriverTestEnvironment _environment;

        public MongoServerFixtureTests(MongoServerFixture fixture)
        {
            _fixture = fixture;
        }

        public async Task InitializeAsync()
        {
            _environment = await _fixture.GetEnvironmentAsync();
        }

        public Task DisposeAsync() => Task.CompletedTask;

        [Fact]
        public void Environment_should_connect_to_the_server_described_by_the_fixture()
        {
            var server = _environment.Server;
            server.Source.Should().Be(_fixture.Source);
            server.Url.Should().NotBeNullOrEmpty();

            var result = _environment.Client.GetDatabase("admin").RunCommand<BsonDocument>(new BsonDocument("ping", 1));
            result["ok"].ToDouble().Should().Be(1);

            var expectedClusterType = server.Topology switch
            {
                MongoServerTopology.Standalone => ClusterType.Standalone,
                MongoServerTopology.ReplicaSet => ClusterType.ReplicaSet,
                MongoServerTopology.ShardedCluster => ClusterType.Sharded,
                _ => ClusterType.LoadBalanced
            };
            DriverTestEnvironment.GetActualClusterType(_environment.Cluster).Should().Be(expectedClusterType);
            _environment.ServerVersion.Should().BeGreaterThan(new SemanticVersion(0, 0, 0));
        }

        [Fact]
        public async Task GetEnvironmentAsync_should_return_the_same_environment_for_the_same_server()
        {
            var server = await _fixture.GetServerAsync();

            var environment = await _fixture.GetEnvironmentAsync(server);

            environment.Should().BeSameAs(_environment);
            environment.DatabaseNamespace.Should().Be(_fixture.DatabaseNamespace);
        }

        [Fact]
        public async Task GetServerWithMultipleShardRoutersAsync_should_reach_all_routers_of_a_sharded_deployment()
        {
            var server = await _fixture.GetServerAsync();

            var serverWithMultipleShardRouters = await _fixture.GetServerWithMultipleShardRoutersAsync();

            serverWithMultipleShardRouters.Topology.Should().Be(server.Topology);
            switch (server.Topology)
            {
                case MongoServerTopology.ShardedCluster:
                    {
                        var environment = await _fixture.GetEnvironmentAsync(serverWithMultipleShardRouters);
                        environment.RequireServer().MultipleMongoses(true);
                        var cluster = environment.Client.GetClusterInternal();
                        DriverTestEnvironment.WaitForAllServersToBeConnected(cluster);
                        cluster.Description.Servers.Count.Should().BeGreaterThan(1);
                        break;
                    }
                case MongoServerTopology.LoadBalanced:
                    break;
                default:
                    serverWithMultipleShardRouters.Should().BeSameAs(server);
                    break;
            }
        }

        [Fact]
        public async Task GetLoadBalancedServerAsync_should_return_a_load_balanced_server_or_skip()
        {
            var server = await _fixture.GetLoadBalancedServerAsync(multipleMongoses: true);

            server.Topology.Should().Be(MongoServerTopology.LoadBalanced);
            var environment = await _fixture.GetEnvironmentAsync(server);
            var result = environment.Client.GetDatabase("admin").RunCommand<BsonDocument>(new BsonDocument("ping", 1));
            result["ok"].ToDouble().Should().Be(1);
        }
    }
}
