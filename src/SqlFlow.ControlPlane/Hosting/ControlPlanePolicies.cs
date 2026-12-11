namespace SqlFlow.ControlPlane.Hosting;

/// <summary>
/// The authorization policies of the control plane's <c>/api/v1</c> surface. Each requires a signed-in caller carrying the
/// scope of the same name (the built-in roles grant them: viewer <c>read</c>; operator <c>read operate author</c>; admin all
/// of them and <c>node</c>), except <see cref="TriggerRequests"/>, which also admits an external trigger's credential.
/// </summary>
public static class ControlPlanePolicies
{
    /// <summary>Reading the estate, runs and everything else the GUI shows: the <c>read</c> scope.</summary>
    public const string Read = "read";

    /// <summary>Triggering and cancelling runs, managing schedules, syncing repositories and scaling pools: the
    /// <c>operate</c> scope.</summary>
    public const string Operate = "operate";

    /// <summary>Authoring changes that go through review, such as pull-request proposals: the <c>author</c> scope.</summary>
    public const string Author = "author";

    /// <summary>Administration: users and roles, repository sources, and the estate's settings: the <c>admin</c> scope.</summary>
    public const string Admin = "admin";

    /// <summary>Making and following trigger requests: the <c>operate</c> scope, or an external trigger's credential, which
    /// reaches these routes and nothing else.</summary>
    public const string TriggerRequests = "trigger-requests";
}
