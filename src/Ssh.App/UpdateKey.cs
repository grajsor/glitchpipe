namespace Ssh.App;

/// <summary>The public halves of the release signing keys (PLAN.md Updates).</summary>
public static class UpdateKey
{
    /// <summary>
    /// SubjectPublicKeyInfo, base64, made with new-update-key.ps1. Any of them may have
    /// signed a release: the one the signing Pi holds, and a spare, once there is one, kept
    /// away from every computer (TOOLING.md, "Signing a release").
    /// </summary>
    public static IReadOnlyList<string> PublicKeys { get; } =
    [
        // Made 2026-12-14; on the signing Pi.
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEr8lBjL3H3r6yrklmxkyaoz/vTK8E/tlUXm9THE8xYmEjYRuuK9G9gr9nWaFUvKq9mh9LrAvXbU6VhLiljQ7y/Q==",
    ];
}
