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

namespace MongoDB.TestHelpers.XunitExtensions
{
    /// <summary>
    /// Registers an assembly-level fixture: the fixture type is instantiated once per test assembly by
    /// the TimeoutEnforcing xunit framework and is injectable into test class, class fixture and
    /// collection fixture constructors. Fixtures may implement <c>IDisposable</c> and/or <c>IAsyncLifetime</c>.
    /// The fixture type must have a public parameterless constructor.
    /// Usage sites may need to suppress analyzer warning xUnit1041, which does not know about this fixture source.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class AssemblyFixtureAttribute : Attribute
    {
        public AssemblyFixtureAttribute(Type fixtureType)
        {
            FixtureType = fixtureType ?? throw new ArgumentNullException(nameof(fixtureType));
        }

        public Type FixtureType { get; }
    }
}
