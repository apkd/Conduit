namespace Conduit;

readonly record struct RefreshAssetDatabaseRecoveryResult(
    ToolExecutionResult Result,
    bool Reachable
);
