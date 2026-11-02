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
                    _assemblyFixtureMappings[fixtureType] = Activator.CreateInstance(fixtureType);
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
