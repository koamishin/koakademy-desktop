using Windows.Security.Credentials;

namespace KoAkademyDesktop.Services.Auth;

public sealed class CredentialVaultService
{
    private const string ResourcePrefix = "KoAkademyDesktop:Token:";

    public void SaveToken(string serverProfileId, string email, string token)
    {
        try
        {
            var vault = new PasswordVault();
            var resource = ResourcePrefix + serverProfileId;

            ClearToken(serverProfileId);
            vault.Add(new PasswordCredential(resource, email, token));
        }
        catch
        {
            // Ignore vault errors on restricted environments; in-memory session still works.
        }
    }

    public (string Email, string Token)? RetrieveToken(string serverProfileId)
    {
        try
        {
            var vault = new PasswordVault();
            var resource = ResourcePrefix + serverProfileId;
            var credentials = vault.FindAllByResource(resource);
            var credential = credentials.FirstOrDefault();
            if (credential is null)
            {
                return null;
            }

            credential.RetrievePassword();
            return string.IsNullOrWhiteSpace(credential.Password)
                ? null
                : (credential.UserName, credential.Password);
        }
        catch
        {
            return null;
        }
    }

    public void ClearToken(string serverProfileId)
    {
        try
        {
            var vault = new PasswordVault();
            var resource = ResourcePrefix + serverProfileId;
            var existing = vault.FindAllByResource(resource);
            foreach (var item in existing)
            {
                vault.Remove(item);
            }
        }
        catch
        {
            // Expected when no credential exists for this resource.
        }
    }
}
