namespace LargoSda.Core;

/// <summary>Answer of ITwoFactorService/RemoveAuthenticator.</summary>
public sealed record RemoveResult(bool Success, int? AttemptsRemaining);

/// <summary>Removes the mobile authenticator with the revocation (R) code. Steam goes back to email codes.</summary>
public sealed class AuthenticatorRemover(HttpClient http)
{
    private const string Iface = "ITwoFactorService";
    private const int ReasonRemovedByUser = 1;
    private const int SchemeEmail = 1;

    public async Task<RemoveResult> RemoveAsync(string revocationCode, string accessToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(revocationCode))
            throw new SteamApiException("В maFile нет R-кода — отвязать Guard без него нельзя.");

        // CTwoFactor_RemoveAuthenticator_Request: revocation_code = 2, revocation_reason = 5, steamguard_scheme = 6.
        var response = await SteamWebApi.CallAsync(http, Iface, "RemoveAuthenticator", HttpMethod.Post, new ProtoWriter()
            .String(2, revocationCode.Trim())
            .Int32(5, ReasonRemovedByUser)
            .Int32(6, SchemeEmail), ct, accessToken);

        var success = response.Bool(1, "success");
        var left = response.Int32(5, "revocation_attempts_remaining");
        return new RemoveResult(success, left);
    }

    /// <summary>Short Russian text for a refusal.</summary>
    public static string Describe(RemoveResult result) =>
        result.AttemptsRemaining is { } n and >= 0
            ? $"Steam не принял R-код. Осталось попыток: {n}."
            : "Steam не принял R-код.";
}

/// <summary>Where the files of accounts without Guard go: a folder next to the maFiles folder.</summary>
public static class UnlinkedFiles
{
    public const string FolderName = "maFiles-отвязанные";

    public static string FolderFor(string maFilesFolder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(maFilesFolder));
        return Path.Combine(Path.GetDirectoryName(full) ?? full, FolderName);
    }

    /// <summary>Moves the file (not copy, nothing is deleted); a clashing name gets a time suffix. Returns the new path.</summary>
    public static string Archive(string maFilePath, string maFilesFolder)
    {
        var target = FolderFor(maFilesFolder);
        Directory.CreateDirectory(target);
        var destination = Path.Combine(target, Path.GetFileName(maFilePath));
        if (File.Exists(destination))
            destination = Path.Combine(target,
                Path.GetFileNameWithoutExtension(maFilePath) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + Path.GetExtension(maFilePath));
        File.Move(maFilePath, destination);
        return destination;
    }
}
