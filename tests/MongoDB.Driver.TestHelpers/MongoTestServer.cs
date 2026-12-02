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

namespace MongoDB.Driver
{
    public enum MongoServerSource
    {
        Environment,
        Local,
        Container
    }

    /// <summary>
    /// Describes the MongoDB deployment a test runs against. Instances are handed out by <see cref="MongoServerFixture"/>.
    /// </summary>
    public sealed class MongoTestServer
    {
        public MongoTestServer(string url, MongoServerSource source, MongoServerTopology topology)
        {
            Url = url;
            Source = source;
            Topology = topology;
        }

        public MongoServerSource Source { get; }

        public MongoServerTopology Topology { get; }

        public string Url { get; }

        public override string ToString() => $"{Url} ({Topology}, {Source})";
    }
}
