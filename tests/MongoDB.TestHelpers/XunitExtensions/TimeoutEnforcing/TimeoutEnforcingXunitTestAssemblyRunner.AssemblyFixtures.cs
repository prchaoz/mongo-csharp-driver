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
using System.Reflection;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace MongoDB.TestHelpers.XunitExtensions.TimeoutEnforcing
{
    internal sealed partial class TimeoutEnforcingXunitTestAssemblyRunner
    {
        private readonly Dictionary<Type, object> _assemblyFixtureMappings = new();

        protected override async Task AfterTestAssemblyStartingAsync()
        {
            await base.AfterTestAssemblyStartingAsync();

            Aggregator.Run(() =>
            {
                var fixtureTypes = ((IReflectionAssemblyInfo)TestAssembly.Assembly).Assembly
                    .GetCustomAttributes(typeof(AssemblyFixtureAttribute), false)
                    .Cast<AssemblyFixtureAttribute>()
                    .Select(a => a.FixtureType)
                    .Distinct()
                    .ToList();

                foreach (var fixtureType in fixtureTypes)
                {
                    if (fixtureType.GetConstructors(BindingFlags.Instance | BindingFlags.Public) is {} constructors)
                    {
                        if (constructors.Length > 1)
                            throw new InvalidOperationException($"Fixture type {fixtureType.FullName} has more than one public constructor.");

                        var parameters = constructors[0].GetParameters();

                        _assemblyFixtureMappings[fixtureType] = parameters.Length switch
                        {
                            0 => Activator.CreateInstance(fixtureType),
                            1 when parameters[0].ParameterType == typeof(IMessageSink) => Activator.CreateInstance(fixtureType, DiagnosticMessageSink),
                            _ => throw new InvalidOperationException($"Fixture type {fixtureType.FullName} has a public constructor with parameters."),
                        };
                    }
                }
            });

            foreach (var asyncFixture in _assemblyFixtureMappings.Values.OfType<IAsyncLifetime>())
            {
                await Aggregator.RunAsync(asyncFixture.InitializeAsync);
            }
        }

        protected override async Task BeforeTestAssemblyFinishedAsync()
        {
            foreach (var asyncFixture in _assemblyFixtureMappings.Values.OfType<IAsyncLifetime>())
            {
                await Aggregator.RunAsync(asyncFixture.DisposeAsync);
            }

            foreach (var disposable in _assemblyFixtureMappings.Values.OfType<IDisposable>())
            {
                Aggregator.Run(disposable.Dispose);
            }

            await base.BeforeTestAssemblyFinishedAsync();
        }
    }
}
