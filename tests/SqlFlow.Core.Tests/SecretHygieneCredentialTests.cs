using SqlFlow.Core.Secrets;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// The credentials a message or a stored document may quote beyond a connection string's keywords: an Authorization
/// header's credential, a bearer token, a URL's user info, a signed URL's signature and signer, a JSON field named as a
/// secret. Each is redacted, while prose, references and code that only resemble one keep their text.
/// </summary>
public sealed class SecretHygieneCredentialTests
{
    [Theory]
    [InlineData("GET /records answered 401 for Bearer eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl", "GET /records answered 401 for Bearer [redacted]")]
    [InlineData("sent bearer 0123456789abcdef0123 twice", "sent bearer [redacted] twice")]
    [InlineData("Authorization: Basic dXNlcjpwYXNzd29yZA== was refused", "Authorization: Basic [redacted] was refused")]
    [InlineData("Proxy-Authorization: NTLM TlRMTVNTUAABAAAA", "Proxy-Authorization: NTLM [redacted]")]
    [InlineData("authorization=token abc", "authorization=token [redacted]")]
    [InlineData("Authorization: Bearer abc", "Authorization: Bearer [redacted]")]
    [InlineData("Authorization: SharedAccessSignature sr=a&sig=b&se=1", "Authorization: SharedAccessSignature [redacted]")]
    public void An_authorization_credential_or_a_bearer_token_is_redacted(string message, string redacted)
        => Assert.Equal(redacted, SecretHygiene.RedactedMessage(message));

    [Theory]
    [InlineData("The server expects the Bearer scheme.")]
    [InlineData("Send a Bearer token, not a Basic one.")]
    [InlineData("Bearer authentication failed.")]
    [InlineData("Authorization: Basic ${env:BASIC_CREDENTIAL}")]
    public void Prose_and_a_referenced_credential_keep_their_text(string message)
        => Assert.Equal(message, SecretHygiene.RedactedMessage(message));

    [Fact]
    public void A_urls_user_info_is_redacted_and_its_host_and_path_kept()
        => Assert.Equal(
            "clone of https://[redacted]@git.example.org/acme/flows.git failed",
            SecretHygiene.RedactedMessage("clone of https://x-access-token:ghx_notAGitHubShape@git.example.org/acme/flows.git failed"));

    [Fact]
    public void A_shared_access_signature_loses_its_signature_and_the_parameters_beside_it()
    {
        var redacted = SecretHygiene.RedactedMessage(
            "PUT https://account.blob.core.windows.net/landing/a.las?sv=2023-11-03&se=2026-10-09T13%3A00%3A00Z&sr=b&sp=cw&sig=AzureSignatureValue%3D failed");

        Assert.Equal(
            "PUT https://account.blob.core.windows.net/landing/a.las?sv=[redacted]&se=[redacted]&sr=[redacted]&sp=[redacted]&sig=[redacted] failed",
            redacted);
    }

    [Fact]
    public void A_signed_s3_url_loses_its_signature_signer_and_session_token_and_keeps_the_rest()
    {
        var redacted = SecretHygiene.RedactedMessage(
            "https://bucket.s3.amazonaws.com/a.las?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=AKIAEXAMPLEKEY%2F20261009%2Fus-east-1%2Fs3%2Faws4_request"
            + "&X-Amz-Date=20261009T120000Z&X-Amz-Expires=3600&X-Amz-Security-Token=FwoGZXIvYXdzEXAMPLETOKEN&X-Amz-SignedHeaders=host&X-Amz-Signature=0123abcdefsignature");

        Assert.DoesNotContain("AKIAEXAMPLEKEY", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("FwoGZXIvYXdzEXAMPLETOKEN", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("0123abcdefsignature", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Expires=3600", redacted, StringComparison.Ordinal);
        Assert.Contains("&X-Amz-Signature=[redacted]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_signed_google_url_loses_its_signature_and_signer_wherever_it_is_quoted()
    {
        var redacted = SecretHygiene.RedactedMessage(
            "X-Goog-Credential=loader%40project.iam.gserviceaccount.com%2F20261009 and X-Goog-Signature=9876fedcbagoogsignature, "
            + "GoogleAccessId=loader@project.iam.gserviceaccount.com");

        Assert.Equal("X-Goog-Credential=[redacted] and X-Goog-Signature=[redacted], GoogleAccessId=[redacted]", redacted);
    }

    [Fact]
    public void Json_fields_named_as_secrets_are_redacted_and_the_rest_kept()
    {
        var redacted = SecretHygiene.RedactedMessage(
            "{\"token_type\":\"Bearer\",\"access_token\":\"tok123\",\"client_secret\" : \"s3cr\\\"et\",\"kind\":\"wks:x:1.0.0\",\"secretRef\":\"${keyvault:vault/name}\",\"token\":\"\"}");

        Assert.Equal(
            "{\"token_type\":\"Bearer\",\"access_token\":\"[redacted]\",\"client_secret\":\"[redacted]\",\"kind\":\"wks:x:1.0.0\",\"secretRef\":\"${keyvault:vault/name}\",\"token\":\"\"}",
            redacted);
    }

    [Theory]
    [InlineData("source:\n  url: https://${env:GIT_USER}:${env:GIT_TOKEN}@git.example.org/acme/flows.git\n")]
    [InlineData("location: https://account.blob.core.windows.net/c?sig=${keyvault:vault/sas}&sp=${env:SAS_PERMISSIONS}")]
    [InlineData("SELECT * FROM dbo.Users u WHERE u.token=@token AND u.password_hash=h.password_hash AND sp=1")]
    [InlineData("SET @sig=N'abc'; EXEC dbo.Rotate @AccessToken=@token, @se=$(Expiry)")]
    [InlineData("A credential travels as token=... in a form, never in a document.")]
    public void A_document_keeps_its_references_and_its_code(string document)
        => Assert.Equal(document, SecretHygiene.RedactedMessage(document));

    [Theory]
    [InlineData("connection: Server=db;Password=hunter2\nquery: SELECT 1\nnext: kept\n", "connection: Server=db;Password=[redacted]\nquery: SELECT 1\nnext: kept\n")]
    [InlineData("connection: Server=db;Pwd=hunter2\r\nquery: SELECT 1\r\n", "connection: Server=db;Pwd=[redacted]\r\nquery: SELECT 1\r\n")]
    [InlineData("Password=my pass phrase;Database=x", "Password=[redacted];Database=x")]
    public void A_keyword_value_ends_at_its_setting_or_its_line_never_taking_the_lines_after_it(string text, string redacted)
        => Assert.Equal(redacted, SecretHygiene.RedactedMessage(text));

    [Fact]
    public void Redacting_twice_changes_nothing_more()
    {
        const string text = "Bearer eyJhbGciOiJIUzI1NiJ9.e30.c2ln at https://u:p@h/x?sig=abc&code=1 with Password=hunter2;";
        var once = SecretHygiene.RedactedMessage(text);

        Assert.Equal(once, SecretHygiene.RedactedMessage(once));
        Assert.Equal("Bearer [redacted] at https://[redacted]@h/x?sig=[redacted]&code=1 with Password=[redacted];", once);
    }

    [Fact]
    public void A_message_has_every_pair_named_as_a_credential_redacted_wherever_it_stands_references_included()
    {
        var redacted = SecretHygiene.RedactCredentials(
            "token=abc sig=${env:SAS} {\"password\":\"\"} https://${env:U}:${env:P}@h Authorization: Basic ${env:B}", "***", RedactionScope.Message);

        Assert.Equal("token=*** sig=*** {\"password\":\"***\"} https://***@h Authorization: Basic ***", redacted);
    }

    [Theory]
    [InlineData("client_secret")]
    [InlineData("clientSecret")]
    [InlineData("password")]
    [InlineData("refresh_token")]
    [InlineData("client_assertion")]
    [InlineData("api_key")]
    [InlineData("AccountKey")]
    [InlineData("x-amz-security-token")]
    [InlineData("X-Goog-Signature")]
    [InlineData("Proxy-Authorization")]
    [InlineData("sig")]
    public void A_name_that_holds_a_secret_is_one(string name)
    {
        Assert.True(SecretHygiene.IsSecretName(name));
        Assert.True(SecretHygiene.IsCredentialParameter(name));
    }

    [Theory]
    [InlineData("client_id", false)]
    [InlineData("token_type", false)]
    [InlineData("scope", false)]
    [InlineData("", false)]
    [InlineData("sv", true)]
    [InlineData("SE", true)]
    [InlineData("X-Amz-Credential", true)]
    [InlineData("AWSAccessKeyId", true)]
    [InlineData("GoogleAccessId", true)]
    public void A_name_that_is_no_secret_is_a_credential_parameter_only_beside_a_signature(string name, bool parameter)
    {
        Assert.False(SecretHygiene.IsSecretName(name));
        Assert.Equal(parameter, SecretHygiene.IsCredentialParameter(name));
    }
}
