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
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver.Authentication;
using MongoDB.Driver.Authentication.Oidc;
using MongoDB.Driver.Core;
using MongoDB.Driver.Core.Bindings;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Configuration;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Misc;
using MongoDB.Driver.Core.Operations;
using MongoDB.Driver.Core.Servers;
using MongoDB.Driver.Core.TestHelpers.XunitExtensions;
using MongoDB.Driver.Core.WireProtocol.Messages.Encoders;
using MongoDB.Driver.TestHelpers;
using Xunit.Sdk;

namespace MongoDB.Driver
{
    /// <summary>
    /// Everything a test needs to talk to one <see cref="MongoTestServer"/>: the shared client and cluster,
    /// factories for dedicated clients and clusters, and the facts about the server that tests gate on.
    /// Instances are created and cached by <see cref="MongoServerFixture.GetEnvironmentAsync"/>.
    /// </summary>
    public sealed class DriverTestEnvironment : IDisposable
    {
        #region static
        public static string GetCryptSharedLibPath() => Environment.GetEnvironmentVariable("CRYPT_SHARED_LIB_PATH");

        // Returns the effective cluster type. For direct connections Description.Type is always
        // Standalone regardless of the actual server type, so the server's reported type is used
        // instead. Throws (rather than skips) if the type cannot be determined: an undeterminable
        // topology is an environment failure, not a "this topology isn't applicable" skip.
        internal static ClusterType GetActualClusterType(IClusterInternal cluster)
        {
            var description = cluster.Description;
            if (description.DirectConnection)
            {
                var serverIsKnown = SpinWait.SpinUntil(
                    () => cluster.Description.Servers.Any(s => s.Type != ServerType.Unknown),
                    TimeSpan.FromSeconds(10));
                if (!serverIsKnown)
                {
                    throw new InvalidOperationException($"Unable to determine cluster type: {cluster.Description}.");
                }
                return cluster.Description.Servers.First(s => s.Type != ServerType.Unknown).Type.ToClusterType();
            }
            // For non-direct connections the cluster machinery resolves Description.Type before tests
            // run, but spin briefly here as well so early-startup invocations don't race against the
            // initial SDAM rounds.
            var typeIsKnown = SpinWait.SpinUntil(
                () => cluster.Description.Type != ClusterType.Unknown,
                TimeSpan.FromSeconds(10));
            if (!typeIsKnown)
            {
                throw new InvalidOperationException($"Unable to determine cluster type: {cluster.Description}.");
            }
            return cluster.Description.Type;
        }

        internal static int GetReplicaSetNumberOfDataBearingMembers(IClusterInternal cluster)
        {
            if (!IsReplicaSet(cluster))
            {
                throw new InvalidOperationException($"Cluster is not a replica set: {cluster.Description}.");
            }

            WaitForAllServersToBeConnected(cluster);
            // Under a directConnect the description only includes the single node being targeted,
            // so this count reflects only that server. RequireServer.ReplicaSetDataBearingMembers(2)
            // therefore correctly skips tests that need multiple members when connected directly.
            return cluster.Description.Servers.Count(s => s.IsDataBearing);
        }

        // Returns true if any server reports an RS member type (Primary, Secondary, Arbiter,
        // Other, or Ghost). Callers that need specifically a data-bearing member should use
        // GetReplicaSetNumberOfDataBearingMembers instead.
        internal static bool IsReplicaSet(IClusterInternal cluster)
        {
            var serverIsKnown = SpinWait.SpinUntil(
                () => cluster.Description.Servers.Any(s => s.Type != ServerType.Unknown),
                TimeSpan.FromSeconds(10));
            if (!serverIsKnown)
            {
                throw new InvalidOperationException($"Unable to determine cluster type: {cluster.Description}.");
            }
            return cluster.Description.Servers.Any(s => s.Type.IsReplicaSetMember());
        }

        internal static bool IsSingleNodeReplicaSet(IClusterInternal cluster)
        {
            // IsReplicaSet spins until at least one server type is known (throwing if it never
            // resolves), so a transient empty / all-Unknown snapshot is never mistaken for "not a
            // replica set".
            if (!IsReplicaSet(cluster))
            {
                return false;
            }
            // Matches both a directConnection to a single RS member and a non-directConnection
            // single-node RS.
            var servers = cluster.Description.Servers;
            return servers.Count == 1 && servers[0].Type.IsReplicaSetMember();
        }

        internal static ICoreSessionHandle StartSession(IClusterInternal cluster, CoreSessionOptions options = null)
        {
            if (AreSessionsSupported(cluster))
            {
                return cluster.StartSession(options);
            }
            else
            {
                return NoCoreSession.NewHandle();
            }
        }

        internal static void WaitForAllServersToBeConnected(IClusterInternal cluster)
        {
            var allServersAreConnected = SpinWait.SpinUntil(() => cluster.Description.Servers.All(s => s.State == ServerState.Connected), TimeSpan.FromSeconds(10));
            if (!allServersAreConnected)
            {
                throw new InvalidOperationException($"Unable to connect to all members of the cluster: {cluster.Description}.");
            }
        }

        internal static DatabaseNamespace CreateDatabaseNamespace(string url)
        {
            var databaseName = url == null ? null : new ConnectionString(url).DatabaseName;
            if (!string.IsNullOrEmpty(databaseName))
            {
                return new DatabaseNamespace(databaseName);
            }

            var timestamp = DateTime.Now.ToString("MMddHHmm");
            return new DatabaseNamespace("Tests" + timestamp);
        }

        internal static CollectionNamespace GetCollectionNamespaceForTestClass(DatabaseNamespace databaseNamespace, Type testClassType)
        {
            var collectionName = TruncateCollectionNameIfTooLong(databaseNamespace, testClassType.Name);
            return new CollectionNamespace(databaseNamespace, collectionName);
        }

        internal static CollectionNamespace GetCollectionNamespaceForTestMethod(DatabaseNamespace databaseNamespace, string className, string methodName)
        {
            var collectionName = TruncateCollectionNameIfTooLong(databaseNamespace, $"{className}-{methodName}");
            return new CollectionNamespace(databaseNamespace, collectionName);
        }

        internal static DatabaseNamespace GetDatabaseNamespaceForTestClass(DatabaseNamespace databaseNamespace, Type testClassType)
        {
            var databaseName = TruncateDatabaseNameIfTooLong(databaseNamespace.DatabaseName + "-" + testClassType.Name);
            return new DatabaseNamespace(databaseName);
        }

        internal static ServerApi GetServerApi()
        {
            var serverApiVersion = Environment.GetEnvironmentVariable("MONGODB_API_VERSION");

            if (serverApiVersion == null)
            {
                return null;
            }

            if (serverApiVersion != "1")
            {
                throw new ArgumentException($"Server API version \"{serverApiVersion}\" is not supported");
            }

            return new ServerApi(ServerApiVersion.V1);
        }

        internal static ClusterBuilder ConfigureX509(ClusterBuilder builder, ConnectionString connectionString)
        {
            if (connectionString.Tls.HasValue &&
                connectionString.Tls.Value &&
                connectionString.AuthMechanism != null &&
                connectionString.AuthMechanism == MongoDBX509Authenticator.MechanismName)
            {
                var certificateFilename = Environment.GetEnvironmentVariable("MONGO_X509_CLIENT_CERTIFICATE_PATH");
                if (certificateFilename != null)
                {
                    builder.ConfigureSsl(ssl =>
                    {
                        var password = Environment.GetEnvironmentVariable("MONGO_X509_CLIENT_CERTIFICATE_PASSWORD");
                        X509Certificate cert;
                        if (password == null)
                        {
                            cert = X509CertificateLoader.LoadCertificateFromFile(certificateFilename);
                        }
                        else
                        {
                            cert = X509CertificateLoader.LoadPkcs12FromFile(certificateFilename, password);
                        }
                        return ssl.With(
                            clientCertificates: new[] { cert });
                    });
                }
            }

            return builder;
        }

        private static bool AreSessionsSupported(ICluster cluster)
        {
            SpinWait.SpinUntil(() => cluster.Description.Servers.Any(s => s.State == ServerState.Connected), TimeSpan.FromSeconds(30));
            var clusterDescription = cluster.Description;
            return
                clusterDescription.Servers.Any(s => s.State == ServerState.Connected) &&
                (clusterDescription.LogicalSessionTimeout.HasValue || clusterDescription.Type == ClusterType.LoadBalanced);
        }

        internal static TimeSpan GetDefaultServerSelectionTimeout()
        {
            var serverSelectionTimeoutString = Environment.GetEnvironmentVariable("MONGO_SERVER_SELECTION_TIMEOUT_MS");
            if (serverSelectionTimeoutString == null)
            {
                serverSelectionTimeoutString = "30000";
            }

            return TimeSpan.FromMilliseconds(int.Parse(serverSelectionTimeoutString));
        }

        private static void EnsureUniqueCluster(MongoClientSettings settings)
        {
            // make the settings unique (as far as the ClusterKey is concerned) by instantiating a new ClusterConfigurator
            var configurator = settings.ClusterConfigurator;
            settings.ClusterConfigurator = b => { configurator?.Invoke(b); };
        }

        private static string TruncateCollectionNameIfTooLong(DatabaseNamespace databaseNamespace, string collectionName)
        {
            var fullNameLength = databaseNamespace.DatabaseName.Length + 1 + collectionName.Length;
            if (fullNameLength <= 120)
            {
                return collectionName;
            }
            else
            {
                var maxCollectionNameLength = 120 - (databaseNamespace.DatabaseName.Length + 1);
                return collectionName.Substring(0, maxCollectionNameLength - 1);
            }
        }

        private static string TruncateDatabaseNameIfTooLong(string databaseName)
        {
            if (databaseName.Length < 64)
            {
                return databaseName;
            }
            else
            {
                return databaseName.Substring(0, 63);
            }
        }
        #endregion

        private readonly Lazy<IMongoClient> _client;
        private readonly Lazy<IClusterInternal> _cluster;
        private readonly CollectionNamespace _collectionNamespace;
        private readonly ConnectionString _connectionString;
        private readonly DatabaseNamespace _databaseNamespace;
        private readonly TimeSpan _defaultServerSelectionTimeout;
        private readonly Lazy<int> _maxWireVersion;
        private readonly MessageEncoderSettings _messageEncoderSettings = new MessageEncoderSettings();
        private readonly Lazy<int> _numberOfMongoses;
        private readonly MongoTestServer _server;
        private readonly ServerApi _serverApi;
        private readonly Lazy<SemanticVersion> _serverVersion;
        private readonly Lazy<string> _storageEngine;
        private TraceSource _traceSource;

        public DriverTestEnvironment(MongoTestServer server)
            : this(server, CreateDatabaseNamespace(Ensure.IsNotNull(server, nameof(server)).Url))
        {
        }

        internal DriverTestEnvironment(MongoTestServer server, DatabaseNamespace databaseNamespace)
        {
            _server = Ensure.IsNotNull(server, nameof(server));
            _databaseNamespace = Ensure.IsNotNull(databaseNamespace, nameof(databaseNamespace));
            _collectionNamespace = new CollectionNamespace(_databaseNamespace, "testcollection");
            _connectionString = new ConnectionString(server.Url);
            _defaultServerSelectionTimeout = GetDefaultServerSelectionTimeout();
            _serverApi = GetServerApi();

            _client = new Lazy<IMongoClient>(() => CreateMongoClient(), isThreadSafe: true);
            _cluster = new Lazy<IClusterInternal>(CreateCluster, isThreadSafe: true);
            _maxWireVersion = new Lazy<int>(GetMaxWireVersion, isThreadSafe: true);
            _numberOfMongoses = new Lazy<int>(GetNumberOfMongoses, isThreadSafe: true);
            _serverVersion = new Lazy<SemanticVersion>(GetServerVersion, isThreadSafe: true);
            _storageEngine = new Lazy<string>(GetStorageEngine, isThreadSafe: true);
        }

        /// <summary>
        /// Gets the shared test client.
        /// </summary>
        public IMongoClient Client => _client.Value;

        internal IClusterInternal Cluster => _cluster.Value;

        public ICluster ClusterWithConnectedPrimary
        {
            get
            {
                var cluster = _cluster.Value;
                if (!SpinWait.SpinUntil(() => cluster.Description.Servers.Any(s => s.Type == ServerType.ReplicaSetPrimary), _defaultServerSelectionTimeout))
                {
                    throw new Exception($"The cluster didn't find a primary during {_defaultServerSelectionTimeout}. The current cluster description: {cluster.Description}.");
                }

                return cluster;
            }
        }

        public CollectionNamespace CollectionNamespace => _collectionNamespace;

        public ConnectionString ConnectionString => _connectionString;

        public DatabaseNamespace DatabaseNamespace => _databaseNamespace;

        public int MaxWireVersion => _maxWireVersion.Value;

        internal MessageEncoderSettings MessageEncoderSettings => _messageEncoderSettings;

        public int NumberOfMongoses => _numberOfMongoses.Value;

        public bool RequireApiVersion => _serverApi != null;

        public MongoTestServer Server => _server;

        public ServerApi ServerApi => _serverApi;

        public SemanticVersion ServerVersion => _serverVersion.Value;

        public string StorageEngine => _storageEngine.Value;

        public ClusterBuilder ConfigureCluster()
        {
            return ConfigureCluster(new ClusterBuilder());
        }

        public ClusterBuilder ConfigureCluster(ClusterBuilder builder)
        {
            builder = builder
                .ConfigureWithConnectionString(_connectionString, _serverApi)
                .ConfigureCluster(c => c.With(serverSelectionTimeout: _defaultServerSelectionTimeout))
                .ConfigureServer(s =>
                {
                    if (Debugger.IsAttached)
                    {
                        s = s.With(heartbeatTimeout: TimeSpan.FromDays(1), serverMonitoringMode: ServerMonitoringMode.Poll);
                    }

                    return s;
                });

            builder = ConfigureX509(builder, _connectionString);

            return ConfigureLogging(builder);
        }

        public ClusterBuilder ConfigureLogging(ClusterBuilder builder)
        {
            var environmentVariable = Environment.GetEnvironmentVariable("MONGO_LOGGING");
            if (environmentVariable == null)
            {
                return builder;
            }

            SourceLevels defaultLevel;
            if (!Enum.TryParse<SourceLevels>(environmentVariable, ignoreCase: true, result: out defaultLevel))
            {
                return builder;
            }

            _traceSource = new TraceSource("mongodb-tests", defaultLevel);
            _traceSource.Listeners.Clear(); // remove the default listener
            var listener = new TextWriterTraceListener(Console.Out);
            listener.TraceOutputOptions = TraceOptions.DateTime;
            _traceSource.Listeners.Add(listener);
            return builder.TraceWith(_traceSource);
        }

        internal IClusterInternal CreateCluster()
        {
            return CreateCluster(b => b);
        }

        internal IClusterInternal CreateCluster(Func<ClusterBuilder, ClusterBuilder> postConfigurator, bool allowDataBearingServers = false)
        {
            var builder = new ClusterBuilder();
            builder = ConfigureCluster(builder);
            builder = postConfigurator(builder);
            return CreateCluster(builder, allowDataBearingServers);
        }

        internal IClusterInternal CreateCluster(ClusterBuilder builder, bool allowDataBearingServers = false)
        {
            var expectedServerKey = allowDataBearingServers ? "Databearing" : "Writable";

            bool hasExpectedServer = false;
            var cluster = builder.BuildClusterInternal();
            cluster.DescriptionChanged += (o, e) =>
            {
                var anyExpectedServer = e.NewClusterDescription.Servers.Any(
                    description => allowDataBearingServers ? description.IsDataBearing : description.Type.IsWritable());
                if (_traceSource != null)
                {
                    _traceSource.TraceEvent(TraceEventType.Information, 0, $"CreateCluster: DescriptionChanged event handler called.");
                    _traceSource.TraceEvent(TraceEventType.Information, 0, $"CreateCluster: any{expectedServerKey}Server = {anyExpectedServer}.");
                    _traceSource.TraceEvent(TraceEventType.Information, 0, $"CreateCluster: new description: {e.NewClusterDescription.ToString()}.");
                }
                Volatile.Write(ref hasExpectedServer, anyExpectedServer);
            };
            if (_traceSource != null)
            {
                _traceSource.TraceEvent(TraceEventType.Information, 0, "CreateCluster: initializing cluster.");
            }
            cluster.Initialize();

            // wait until the cluster has connected to the expected server
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref hasExpectedServer), TimeSpan.FromSeconds(30)))
            {
                var message = $"Test cluster has no {expectedServerKey.ToLower()} server. Client view of the cluster is {cluster.Description}.";
                throw new Exception(message);
            }

            if (_traceSource != null)
            {
                _traceSource.TraceEvent(TraceEventType.Information, 0, $"CreateCluster: {expectedServerKey.ToLower()} server found.");
            }

            return cluster;
        }

        public IMongoClient CreateMongoClient(LoggingSettings loggingSettings) =>
            CreateMongoClient((MongoClientSettings s) => { s.LoggingSettings = loggingSettings; });

        public IMongoClient CreateMongoClient(Action<ClusterBuilder> clusterConfigurator) =>
            CreateMongoClient((MongoClientSettings s) => s.ClusterConfigurator = clusterConfigurator);

        public IMongoClient CreateMongoClient(
            Action<MongoClientSettings> clientSettingsConfigurator = null,
            bool waitForAllServersToBeConnected = false)
        {
            var clientSettings = MongoClientSettings.FromUrl(new MongoUrl(_connectionString.ToString()));
            clientSettings.ServerApi = _serverApi;
            clientSettings.TranslationOptions = GetTranslationOptions();
            clientSettings.ClusterSource = DisposingClusterSource.Instance;

            EnsureUniqueCluster(clientSettings);
            clientSettingsConfigurator?.Invoke(clientSettings);

            if (clientSettings.Credential?.Mechanism == OidcSaslMechanism.MechanismName)
            {
                OidcCallbackAdapterCachingFactory.Instance.Reset();
            }

            var client = new MongoClient(clientSettings);
            if (waitForAllServersToBeConnected)
            {
                WaitForAllServersToBeConnected(client.GetClusterInternal());
            }

            return client;
        }

        public IMongoClient CreateMongoClient(EventCapturer capturer, LoggingSettings loggingSettings = null) =>
            CreateMongoClient((ClusterBuilder c) =>
                {
                    c.Subscribe(capturer);
                    c.ConfigureLoggingSettings(_ => loggingSettings);
                });

        public IMongoClient CreateMongoClient(MongoClientSettings settings)
        {
            EnsureUniqueCluster(settings);
            settings.ClusterSource = DisposingClusterSource.Instance;

            return new MongoClient(settings);
        }

        public void Dispose()
        {
            if (_client.IsValueCreated)
            {
                _client.Value.Dispose();
            }

            if (_cluster.IsValueCreated)
            {
                _cluster.Value.Dispose();
            }
        }

        public MongoClientSettings GetClientSettings()
        {
            var clientSettings = MongoClientSettings.FromUrl(new MongoUrl(_connectionString.ToString()));

            if (Debugger.IsAttached)
            {
                clientSettings.HeartbeatTimeout = TimeSpan.FromDays(1);
                clientSettings.ServerMonitoringMode = ServerMonitoringMode.Poll;
            }

            clientSettings.ServerSelectionTimeout = _defaultServerSelectionTimeout;
            clientSettings.ClusterConfigurator = cb => ConfigureLogging(cb);
            clientSettings.ServerApi = _serverApi;
            clientSettings.TranslationOptions = GetTranslationOptions();
            clientSettings.ClusterSource = DisposingClusterSource.Instance;

            return clientSettings;
        }

        public CollectionNamespace GetCollectionNamespaceForTestClass(Type testClassType) =>
            GetCollectionNamespaceForTestClass(_databaseNamespace, testClassType);

        public CollectionNamespace GetCollectionNamespaceForTestMethod(string className, string methodName) =>
            GetCollectionNamespaceForTestMethod(_databaseNamespace, className, methodName);

        public ConnectionDescription GetConnectionDescription()
        {
            var cluster = Client.GetClusterInternal();
            using (var binding = new ReadWriteBindingHandle(new WritableServerBinding(cluster)))
            using (var operationContext = new OperationContext(NoCoreSession.NewHandle()))
            using (var channelSource = binding.GetWriteChannelSource(operationContext))
            using (var channel = channelSource.GetChannel(operationContext))
            {
                return channel.ConnectionDescription;
            }
        }

        public DatabaseNamespace GetDatabaseNamespaceForTestClass(Type testClassType) =>
            GetDatabaseNamespaceForTestClass(_databaseNamespace, testClassType);

        public BsonDocument GetServerParameters()
        {
            return RunAdminReadCommand(_cluster.Value, new BsonDocument("getParameter", new BsonString("*")), ReadPreference.Primary);
        }

        public ExpressionTranslationOptions GetTranslationOptions()
        {
            var compatibilityLevel = MaxWireVersion.ToServerVersion();
            return new ExpressionTranslationOptions
            {
                CompatibilityLevel = compatibilityLevel
            };
        }

        /// <summary>
        /// Starts the fluent checks that skip a test when the server does not meet its requirements.
        /// </summary>
        public RequireServer RequireServer() => Core.TestHelpers.XunitExtensions.RequireServer.Check(this);

        public bool ShouldSkipMongocryptdTests_SERVER_106469() =>
            RequirePlatform.GetCurrentOperatingSystem() == SupportedOperatingSystem.Windows &&
            ServerVersion >= new SemanticVersion(8, 1, 9999);

        public void SkipMongocryptdTests_SERVER_106469(bool checkForSharedLib = false)
        {
            if (ShouldSkipMongocryptdTests_SERVER_106469() &&
                (!checkForSharedLib || GetCryptSharedLibPath() == null))
            {
                throw new SkipException("Test skipped because of SERVER-106469.");
            }
        }

        internal ICoreSessionHandle StartSession()
        {
            return StartSession(_cluster.Value);
        }

        private IEnumerable<BsonDocument> FindDocuments(IClusterInternal cluster, CollectionNamespace collectionNamespace)
        {
            using (var session = StartSession(cluster))
            using (var operationContext = new OperationContext(session))
            using (var binding = new ReadBindingHandle(new ReadPreferenceBinding(cluster, ReadPreference.Primary)))
            {
                var operation = new FindOperation<BsonDocument>(collectionNamespace, BsonDocumentSerializer.Instance, _messageEncoderSettings);

                return operation.Execute(operationContext, binding).ToList();
            }
        }

        private int GetMaxWireVersion()
        {
            var response = RunAdminReadCommand(_cluster.Value, new BsonDocument("hello", 1), ReadPreference.Primary);
            return response["maxWireVersion"].AsInt32;
        }

        private int GetNumberOfMongoses()
        {
            var clusterType = _cluster.Value.Description.Type;
            if (clusterType == ClusterType.Sharded || clusterType == ClusterType.LoadBalanced)
            {
                var mongosCollection = new CollectionNamespace("config", "mongos");
                var mongosDocuments = FindDocuments(_cluster.Value, mongosCollection).ToList();
                return mongosDocuments.Count;
            }
            else
            {
                throw new InvalidOperationException("Cluster is not sharded or load balanced.");
            }
        }

        private SemanticVersion GetServerVersion()
        {
            var response = RunAdminReadCommand(_cluster.Value, new BsonDocument("buildinfo", 1), ReadPreference.Primary);
            return SemanticVersion.Parse(response["version"].AsString);
        }

        private string GetStorageEngine()
        {
            string result;

            var clusterType = _cluster.Value.Description.Type;
            switch (clusterType)
            {
                case ClusterType.LoadBalanced:
                    // Load balancing only supported for servers higher than 50
                    result = "wiredTiger";
                    break;
                case ClusterType.Sharded:
                    {
                        // mongos cannot provide this data directly, so we need connection to a particular mongos shard
                        var shardsCollection = new CollectionNamespace("config", "shards");
                        var shards = FindDocuments(_cluster.Value, shardsCollection).FirstOrDefault();
                        if (shards != null)
                        {
                            var fullHosts = shards["host"].AsString; // for example: "shard01/localhost:27018,localhost:27019,localhost:27020"
                            var firstHost = fullHosts.Substring(fullHosts.IndexOf('/') + 1).Split(',')[0];
                            using (var cluster = CreateCluster(
                                configurator => configurator.ConfigureCluster(cs => cs.With(endPoints: new[] { EndPointHelper.Parse(firstHost) })),
                                allowDataBearingServers: true))
                            {
                                result = GetStorageEngineForCluster(cluster);
                            }
                        }
                        else
                        {
                            throw new InvalidOperationException("mongos has not been found.");
                        }
                        break;
                    }

                default:
                    result = GetStorageEngineForCluster(_cluster.Value);
                    break;
            }

            return result ?? "wiredTiger";

            string GetStorageEngineForCluster(IClusterInternal cluster)
            {
                var response = RunAdminReadCommand(cluster, new BsonDocument("serverStatus", 1), ReadPreference.PrimaryPreferred);
                if (response.TryGetValue("storageEngine", out var storageEngine) && storageEngine.AsBsonDocument.TryGetValue("name", out var name))
                {
                    return name.AsString;
                }

                return null;
            }
        }

        private BsonDocument RunAdminReadCommand(IClusterInternal cluster, BsonDocument command, ReadPreference readPreference)
        {
            using (var session = StartSession(cluster))
            using (var operationContext = new OperationContext(session))
            using (var binding = new ReadBindingHandle(new ReadPreferenceBinding(cluster, readPreference)))
            {
                var operation = new ReadCommandOperation<BsonDocument>(DatabaseNamespace.Admin, command, BsonDocumentSerializer.Instance, _messageEncoderSettings);
                return operation.Execute(operationContext, binding);
            }
        }
    }
}
