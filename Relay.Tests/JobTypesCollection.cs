using Xunit;

namespace Relay.Tests;

/// <summary>Tests that populate the static job type registry, which must not happen twice at once.</summary>
[CollectionDefinition("JobTypes", DisableParallelization = true)]
public sealed class JobTypesCollection;
