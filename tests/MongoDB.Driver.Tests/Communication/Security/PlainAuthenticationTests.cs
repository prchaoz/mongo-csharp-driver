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
using System.Linq;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.TestHelpers.XunitExtensions;
using Xunit;

namespace MongoDB.Driver.Tests.Communication.Security
{
    [Trait("Category", "Authentication")]
    [Trait("Category", "PlainMechanism")]
    public class PlainAuthenticationTests
    {
        private static readonly string __collectionName = "test";

        private readonly MongoServerFixture _fixture;
        private MongoClientSettings _settings;

        public PlainAuthenticationTests(MongoServerFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public async Task TestNoCredentials()
        {
            RequireEnvironment.Check().EnvironmentVariable("PLAIN_AUTH_TESTS_ENABLED");
            await InitializeSettingsAsync();
            _settings.Credential = null;
            var client = new MongoClient(_settings);

            Assert.Throws<MongoCommandException>(() =>
            {
                client
                    .GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(__collectionName)
                    .CountDocuments(new BsonDocument());
            });
        }

        [Fact]
        public async Task TestSuccessfulAuthentication()
        {
            RequireEnvironment.Check().EnvironmentVariable("PLAIN_AUTH_TESTS_ENABLED");
            await InitializeSettingsAsync();
            var client = new MongoClient(_settings);

            var result = client
                .GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                .GetCollection<BsonDocument>(__collectionName)
                .FindSync(new BsonDocument())
                .ToList();

            Assert.NotNull(result);
        }

        [Fact]
        public async Task TestBadPassword()
        {
            RequireEnvironment.Check().EnvironmentVariable("PLAIN_AUTH_TESTS_ENABLED");
            await InitializeSettingsAsync();
            var currentCredential = _settings.Credential;
            _settings.Credential = MongoCredential.CreatePlainCredential(currentCredential.Source, currentCredential.Username, "wrongPassword");

            var client = new MongoClient(_settings);

            Assert.Throws<MongoAuthenticationException>(() =>
            {
                client
                    .GetDatabase(_fixture.DatabaseNamespace.DatabaseName)
                    .GetCollection<BsonDocument>(__collectionName)
                    .FindSync(new BsonDocument())
                    .ToList();
            });
        }

        private async Task InitializeSettingsAsync()
        {
            // only the url of the server is needed, and only once the test is known to be enabled
            var server = await _fixture.GetServerAsync();
            _settings = MongoClientSettings.FromUrl(new MongoUrl(server.Url));
        }
    }
}
