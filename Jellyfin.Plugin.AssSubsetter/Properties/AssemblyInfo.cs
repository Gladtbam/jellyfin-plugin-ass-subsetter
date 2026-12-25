using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Jellyfin.Plugin.AssSubsetter.Tests")]
[assembly: InternalsVisibleTo("Jellyfin.Plugin.AssSubsetter.Benchmarks")]
// Lets mocks implement the internal members of public interfaces.
[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]
