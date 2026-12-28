namespace Ssh.App;

/// <summary>The public halves of the release signing keys (PLAN.md Updates).</summary>
public static class UpdateKey
{
    /// <summary>
    /// SubjectPublicKeyInfo in base64, made with new-update-key.ps1. Any of these may have signed a release: the
    /// signing Pi's key, or the spare that is kept away from every computer (TOOLING.md, "Signing a release").
    /// </summary>
    public static IReadOnlyList<string> PublicKeys { get; } =
    [
        // On the signing Pi.
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEr8lBjL3H3r6yrklmxkyaoz/vTK8E/tlUXm9THE8xYmEjYRuuK9G9gr9nWaFUvKq9mh9LrAvXbU6VhLiljQ7y/Q==",
        // The spare.
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE1aWugQCtLOUj4FJ7aobLhqFjq5ZkiXVhnw+3v37wWHQE7xPbhLDj+AlIs8XgXxprnM/gm/XxWRQLH9fmp70j8Q==",
    ];
}
