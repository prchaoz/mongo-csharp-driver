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
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using MongoDB.Bson;
using MongoDB.Driver.Core;
using MongoDB.Driver.Core.Events;
using MongoDB.Driver.Core.TestHelpers.XunitExtensions;
using MongoDB.Driver.TestHelpers;
using MongoDB.TestHelpers.XunitExtensions;
using Xunit;

namespace MongoDB.Driver.Tests
{
    [Trait("Category", "Integration")]
    public class CausalConsistencyTests : IAsyncLifetime
    {
        private readonly MongoServerFixture _fixture;
        private DriverTestEnvironment _environment;

        public CausalConsistencyTests(MongoServerFixture fixture)
        {
            _fixture = fixture;
        }

        public async Task InitializeAsync()
        {
            _environment = await _fixture.GetEnvironmentAsync();
        }

        public Task DisposeAsync() => Task.CompletedTask;

        [Fact]
        public void OperationTime_should_have_no_value_on_a_newly_created_ClientSession()
        {
            _environment.RequireServer().SupportsCausalConsistency();

            using (var client = GetClient(new EventCapturer()))
            using (var session = client.StartSession())
            {
                session.OperationTime.Should().BeNull();
            }
        }

        [Fact]
        public void AfterClusterTime_should_be_empty_on_the_first_operation()
        {
            _environment.RequireServer().SupportsCausalConsistency();

            var events = new EventCapturer().Capture<CommandStartedEvent>(x => x.CommandName == "aggregate");
            using (var client = GetClient(events))
            using (var session = client.StartSession())
            {
                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .CountDocuments(session, FilterDefinition<BsonDocument>.Empty);

                var commandStartedEvent = (CommandStartedEvent)events.Next();
                commandStartedEvent.Command.GetValue("readConcern", null).Should().BeNull();
            }
        }

        [Fact]
        public void Session_OperationTime_should_get_updated_after_an_operation()
        {
            _environment.RequireServer().SupportsCausalConsistency();

            var events = new EventCapturer()
                .Capture<CommandStartedEvent>(x => x.CommandName == "aggregate")
                .Capture<CommandSucceededEvent>(x => x.CommandName == "aggregate");
            using (var client = GetClient(events))
            using (var session = client.StartSession())
            {
                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .CountDocuments(session, FilterDefinition<BsonDocument>.Empty);

                var commandStartedEvent = (CommandStartedEvent)events.Next();
                commandStartedEvent.Command.GetValue("readConcern", null).Should().BeNull();

                var commandSucceededEvent = (CommandSucceededEvent)events.Next();
                session.OperationTime.Should().Be(commandSucceededEvent.Reply.GetValue("operationTime"));
            }
        }

        [Fact]
        public void AfterClusterTime_should_be_sent_after_the_first_read_operation()
        {
            _environment.RequireServer().SupportsCausalConsistency();

            var events = new EventCapturer()
                .Capture<CommandStartedEvent>(x => x.CommandName == "aggregate")
                .Capture<CommandSucceededEvent>(x => x.CommandName == "find");
            using (var client = GetClient(events))
            using (var session = client.StartSession())
            {
                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .FindSync(session, FilterDefinition<BsonDocument>.Empty, new FindOptions<BsonDocument, BsonDocument> { Limit = 1 });

                var commandSucceededEvent = (CommandSucceededEvent)events.Next();
                session.OperationTime.Should().Be(commandSucceededEvent.Reply.GetValue("operationTime"));
                var operationTime = session.OperationTime;

                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .CountDocuments(session, FilterDefinition<BsonDocument>.Empty);

                var commandStartedEvent = (CommandStartedEvent)events.Next();
                commandStartedEvent.Command["readConcern"]["afterClusterTime"].AsBsonTimestamp.Should().Be(operationTime);
            }
        }

        [Fact]
        public void AfterClusterTime_should_be_sent_after_the_first_write_operation()
        {
            _environment.RequireServer().SupportsCausalConsistency();

            var events = new EventCapturer()
                .Capture<CommandStartedEvent>(x => x.CommandName == "aggregate")
                .Capture<CommandSucceededEvent>(x => x.CommandName == "insert");
            using (var client = GetClient(events))
            using (var session = client.StartSession())
            {
                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .InsertOne(session, new BsonDocument("x", 1));

                var commandSucceededEvent = (CommandSucceededEvent)events.Next();
                session.OperationTime.Should().Be(commandSucceededEvent.Reply.GetValue("operationTime"));
                var operationTime = session.OperationTime;

                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .CountDocuments(session, FilterDefinition<BsonDocument>.Empty);

                var commandStartedEvent = (CommandStartedEvent)events.Next();
                commandStartedEvent.Command["readConcern"]["afterClusterTime"].AsBsonTimestamp.Should().Be(operationTime);
            }
        }

        [Fact]
        public void AfterClusterTime_should_not_be_sent_when_the_session_is_not_causally_consistent()
        {
            _environment.RequireServer().SupportsCausalConsistency();

            var events = new EventCapturer()
                .Capture<CommandStartedEvent>(x => x.CommandName == "aggregate");
            using (var client = GetClient(events))
            using (var session = client.StartSession(new ClientSessionOptions { CausalConsistency = false }))
            {
                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .CountDocuments(session, FilterDefinition<BsonDocument>.Empty);

                var commandStartedEvent = (CommandStartedEvent)events.Next();
                commandStartedEvent.Command.Contains("readConcern").Should().BeFalse();
            }
        }

        [Fact]
        public void ReadConcern_should_not_include_level_when_using_the_server_default()
        {
            _environment.RequireServer().SupportsCausalConsistency();

            var events = new EventCapturer()
                .Capture<CommandStartedEvent>(x => x.CommandName == "aggregate");
            using (var client = GetClient(events))
            using (var session = client.StartSession())
            {
                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .InsertOne(session, new BsonDocument("x", 1));

                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .WithReadConcern(ReadConcern.Default)
                    .CountDocuments(session, FilterDefinition<BsonDocument>.Empty);

                var commandStartedEvent = (CommandStartedEvent)events.Next();
                commandStartedEvent.Command["readConcern"].AsBsonDocument.Contains("level").Should().BeFalse();
            }
        }

        [Fact]
        public void ReadConcern_should_include_level_when_not_using_the_server_default()
        {
            _environment.RequireServer().SupportsCausalConsistency();

            var events = new EventCapturer()
                .Capture<CommandStartedEvent>(x => x.CommandName == "aggregate");
            using (var client = GetClient(events))
            using (var session = client.StartSession())
            {
                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .InsertOne(session, new BsonDocument("x", 1));

                client.GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(_fixture.CollectionNamespace.CollectionName)
                    .WithReadConcern(ReadConcern.Majority)
                    .CountDocuments(session, FilterDefinition<BsonDocument>.Empty);

                var commandStartedEvent = (CommandStartedEvent)events.Next();
                commandStartedEvent.Command["readConcern"].AsBsonDocument.Contains("level").Should().BeTrue();
                commandStartedEvent.Command["readConcern"].AsBsonDocument.Contains("afterClusterTime").Should().BeTrue();
            }
        }

        private IMongoClient GetClient(EventCapturer capturer)
        {
            return _environment.CreateMongoClient(capturer);
        }
    }
}
