using Islewatch.Core.Contracts;
using Windows.Security.Credentials;

namespace Islewatch.Windows.Security;

/// <summary>
/// Windows PasswordVault implementation of ISecretStore (PRD §9.1, SEC-2).
/// Stores AI API keys exclusively in Windows Credential Locker — never in settings files or logs.
/// </summary>
public sealed class PasswordVaultSecretStore : ISecretStore
{
    private const string ResourceName = "Islewatch.Secrets";
    private const string LegacyResourceName = "IslandApp.Secrets"; // the app's former name

    public string? GetSecret(string key)
    {
        if (Read(ResourceName, key) is { } secret) return secret;
        if (Read(LegacyResourceName, key) is not { } legacy) return null;

        try
        {
            // Add before removing, so the key is never missing from both places.
            new PasswordVault().Add(new PasswordCredential(ResourceName, key, legacy));
            Remove(LegacyResourceName, key);
        }
        catch
        {
            // Keep the old entry; the next read tries again.
        }
        return legacy;
    }

    public void SetSecret(string key, string value)
    {
        DeleteSecret(key);
        if (string.IsNullOrWhiteSpace(value)) return;

        var vault = new PasswordVault();
        vault.Add(new PasswordCredential(ResourceName, key, value.Trim()));
    }

    public void DeleteSecret(string key)
    {
        Remove(ResourceName, key);
        Remove(LegacyResourceName, key);
    }

    public void DeleteAllSecrets()
    {
        RemoveAll(ResourceName);
        RemoveAll(LegacyResourceName);
    }

    private static string? Read(string resource, string key)
    {
        try
        {
            var cred = new PasswordVault().Retrieve(resource, key);
            cred.RetrievePassword();
            return cred.Password;
        }
        catch
        {
            return null; // Not present
        }
    }

    private static void Remove(string resource, string key)
    {
        try
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(resource, key));
        }
        catch
        {
            // Not present
        }
    }

    private static void RemoveAll(string resource)
    {
        try
        {
            var vault = new PasswordVault();
            foreach (var c in vault.FindAllByResource(resource))
            {
                vault.Remove(c);
            }
        }
        catch
        {
            // None present
        }
    }
}
