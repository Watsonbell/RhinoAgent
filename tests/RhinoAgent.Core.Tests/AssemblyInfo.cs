using Xunit;

// WorkspaceGuard is process-global static state shared by the isolated Core ALC and the plugin;
// tests that configure it must not run in parallel with each other.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
