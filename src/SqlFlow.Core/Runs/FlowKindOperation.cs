namespace SqlFlow.Core.Runs;

/// <summary>
/// One operation a run of a registered flow kind can perform, as the kind declares it: the name a trigger, a schedule
/// or the CLI passes (<see cref="RunParameters.Operation"/>), the label and description an operator reads when choosing
/// it, whether it writes to the flow's target (so a client can ask for confirmation before it does), and whether it
/// destroys or reverses what earlier runs wrote (so an AI client is never the one to start it).
/// </summary>
/// <param name="Name">The operation name: lowercase letters, digits and '-', as <see cref="RunParameters.ValidateKindArguments"/> accepts.</param>
/// <param name="Label">A short human label.</param>
/// <param name="Description">One sentence saying what the operation does.</param>
/// <param name="WritesTarget">True when the operation changes the flow's target rather than only reading it.</param>
/// <param name="Destructive">True when the operation destroys or reverses what earlier runs wrote (removes what they wrote
/// to the target, takes a run back, deletes the record kept of what they wrote) rather than adding to it. The control
/// plane refuses such an operation to an AI client (a call an MCP server marks, an assistant run's token): a person
/// starts it in the GUI or with the <c>sqlflow</c> CLI. An operation that writes only what the flow's source and
/// definition say is not destructive, even when it replaces a value an earlier run wrote.</param>
public sealed record FlowKindOperation(string Name, string Label, string Description, bool WritesTarget, bool Destructive = false);
