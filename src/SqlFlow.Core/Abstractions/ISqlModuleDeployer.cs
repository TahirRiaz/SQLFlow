using SqlFlow.Core.SqlModules;

namespace SqlFlow.Core.Abstractions;

/// <summary>
/// Keeps a flow's SQL modules (its <c>sqlModules:</c> files) on the flow's target: each module is compared with the
/// definition the database holds and deployed with <c>CREATE OR ALTER</c> only when the database lacks it or holds
/// another one. A module whose name the database already uses for an object of another type is refused, never dropped.
/// </summary>
public interface ISqlModuleDeployer
{
    /// <summary>
    /// Deploys <paramref name="modules"/> in order on <paramref name="connectionString"/>, in
    /// <paramref name="database"/> when one is given (the connection's own database otherwise). Every statement is passed
    /// to <paramref name="trace"/> (step, SQL) before it runs, and a replaced definition is passed under
    /// <see cref="SqlModuleDeployment.ReplacedStep"/> before the replace, so the run's trace keeps it.
    /// </summary>
    Task<IReadOnlyList<SqlModuleDeployment>> DeployAsync(
        string connectionString, string? database, IReadOnlyList<SqlModule> modules, Action<string, string> trace,
        CancellationToken ct = default);
}
