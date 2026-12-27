using Island.Core.Contracts;
using Windows.Security.Credentials;

namespace Island.Windows.Security;

/// <summary>
/// Windows PasswordVault implementation of ISecretStore (PRD §9.1, SEC-2).
/// Stores AI API keys exclusively in Windows Credential Locker — never in settings files or logs.
/// </summary>
public sealed class PasswordVaultSecretStore : ISecretStore
{
    private const string ResourceName = "IslandApp.Secrets";

    public string? GetSecret(string key)
    {
        try
        {
            var vault = new PasswordVault();
            var cred = vault.Retrieve(ResourceName, key);
            cred.RetrievePassword();
            return cred.Password;
        }
        catch
        {
            return null;
        }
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
        try
        {
            var vault = new PasswordVault();
            var existing = vault.Retrieve(ResourceName, key);
            vault.Remove(existing);
        }
        catch
        {
            // Not present
        }
    }

    public void DeleteAllSecrets()
    {
        try
        {
            var vault = new PasswordVault();
            var creds = vault.FindAllByResource(ResourceName);
            foreach (var c in creds)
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
