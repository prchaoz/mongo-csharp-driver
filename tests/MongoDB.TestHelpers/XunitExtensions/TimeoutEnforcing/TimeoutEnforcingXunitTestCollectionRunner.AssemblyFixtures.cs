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
using System.Linq;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace MongoDB.TestHelpers.XunitExtensions.TimeoutEnforcing
{
    internal sealed partial class TimeoutEnforcingXunitTestCollectionRunner
    {
        private readonly IReadOnlyDictionary<Type, object> _assemblyFixtureMappings;

        // Mirrors XunitTestCollectionRunner.CreateCollectionFixture (xunit 2.4.2) with assembly fixtures
        // added as an additional constructor-argument source.
        protected override void CreateCollectionFixture(Type fixtureType)
        {
            var constructors = fixtureType.GetConstructors().Where(c => !c.IsStatic).ToList();
            if (constructors.Count != 1)
            {
                Aggregator.Add(new TestClassException($"Collection fixture type '{fixtureType.FullName}' may only define a single public constructor."));
                return;
            }

            var constructor = constructors[0];
            var parameters = constructor.GetParameters();
            var arguments = new object[parameters.Length];
            var missingParameters = new List<string>();

            for (var i = 0; i < parameters.Length; i++)
            {
                var parameter = parameters[i];
                if (_assemblyFixtureMappings.TryGetValue(parameter.ParameterType, out var assemblyFixture))
                {
                    arguments[i] = assemblyFixture;
                }
                else if (parameter.ParameterType == typeof(IMessageSink))
                {
                    arguments[i] = DiagnosticMessageSink;
                }
                else
                {
                    missingParameters.Add($"{parameter.ParameterType.Name} {parameter.Name}");
                }
            }

            if (missingParameters.Count > 0)
            {
                Aggregator.Add(new TestClassException(
                    $"Collection fixture type '{fixtureType.FullName}' had one or more unresolved constructor arguments: {string.Join(", ", missingParameters)}"));
                return;
            }

            Aggregator.Run(() => CollectionFixtureMappings[fixtureType] = constructor.Invoke(arguments));
        }

        // Collection fixtures take precedence over assembly fixtures of the same type.
        private IDictionary<Type, object> GetCombinedFixtureMappings()
        {
            var combined = new Dictionary<Type, object>();
            foreach (var mapping in _assemblyFixtureMappings)
            {
                combined[mapping.Key] = mapping.Value;
            }

            foreach (var mapping in CollectionFixtureMappings)
            {
                combined[mapping.Key] = mapping.Value;
            }

            return combined;
        }
    }
}
