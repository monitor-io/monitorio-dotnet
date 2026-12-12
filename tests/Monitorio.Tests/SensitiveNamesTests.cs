namespace Monitorio.Tests;

public class SensitiveNamesTests
{
    [Theory]
    [InlineData("password")]
    [InlineData("Password")]
    [InlineData("user_password")]
    [InlineData("passwd")]
    [InlineData("apiKey")]
    [InlineData("api_key")]
    [InlineData("API-KEY")]
    [InlineData("apikey")]
    [InlineData("key")]
    [InlineData("token")]
    [InlineData("access_token")]
    [InlineData("RefreshToken")]
    [InlineData("client_secret")]
    [InlineData("authorization")]
    [InlineData("auth")]
    [InlineData("session")]
    [InlineData("sessionId")]
    [InlineData("csrf")]
    [InlineData("jwt")]
    [InlineData("dsn")]
    [InlineData("connectionString")]
    [InlineData("card")]
    [InlineData("creditCard")]
    [InlineData("cvv")]
    [InlineData("ssn")]
    [InlineData("otp")]
    [InlineData("OTP")]
    [InlineData("pin")]
    [InlineData("userPin")]
    [InlineData("otp_code")]
    [InlineData("verification_code")]
    [InlineData("twoFactorCode")]
    [InlineData("\uFF50assword")]
    public void Names_of_credentials_and_one_time_codes_are_sensitive(string name)
    {
        Assert.True(SensitiveNames.IsSensitive(name));
        Assert.True(SensitiveNames.IsSensitiveRequestParameter(name));
        Assert.True(SensitiveNames.IsSensitiveRequestParameter(name, inQuery: true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("id")]
    [InlineData("name")]
    [InlineData("email")]
    [InlineData("page")]
    [InlineData("monkey")]
    [InlineData("keyboard")]
    [InlineData("lesson")]
    [InlineData("className")]
    [InlineData("author")]
    [InlineData("pinned")]
    [InlineData("opinion")]
    [InlineData("spin")]
    [InlineData("discard")]
    [InlineData("sessionCount")]
    [InlineData("signature_count")]
    [InlineData("statusCode")]
    [InlineData("zip_code")]
    public void Everyday_names_are_not_sensitive(string name)
    {
        Assert.False(SensitiveNames.IsSensitive(name));
        Assert.False(SensitiveNames.IsSensitiveRequestParameter(name));
        Assert.False(SensitiveNames.IsSensitiveRequestParameter(name, inQuery: true));
    }

    [Fact]
    public void A_null_name_is_not_sensitive()
    {
        Assert.False(SensitiveNames.IsSensitive(null));
        Assert.False(SensitiveNames.IsSensitiveRequestParameter(null, inQuery: true));
    }

    [Theory]
    [InlineData("code")]
    [InlineData("Code")]
    [InlineData("oauth.code")]
    public void A_bare_code_is_a_credential_in_a_request_and_a_status_elsewhere(string name)
    {
        Assert.True(SensitiveNames.IsSensitiveRequestParameter(name));
        Assert.True(SensitiveNames.IsSensitiveRequestParameter(name, inQuery: true));
        Assert.False(SensitiveNames.IsSensitive(name));
    }

    [Theory]
    [InlineData("x-api-key")]
    [InlineData("private_key")]
    [InlineData("AccessKeys")]
    [InlineData("client-key")]
    [InlineData("KEY")]
    public void Key_after_a_word_that_says_what_it_unlocks_is_sensitive_everywhere(string name)
    {
        Assert.True(SensitiveNames.IsSensitive(name));
        Assert.True(SensitiveNames.IsSensitiveRequestParameter(name));
    }

    [Theory]
    [InlineData("inner_key")]
    [InlineData("cache_key")]
    [InlineData("sort_key")]
    [InlineData("partitionKey")]
    [InlineData("key_id")]
    public void Other_names_with_the_word_key_are_sensitive_in_a_request_only(string name)
    {
        Assert.True(SensitiveNames.IsSensitiveRequestParameter(name));
        Assert.False(SensitiveNames.IsSensitive(name));
    }

    [Theory]
    [InlineData("state")]
    [InlineData("refresh")]
    public void OAuth_names_with_everyday_meanings_are_sensitive_in_a_query_only(string name)
    {
        Assert.True(SensitiveNames.IsSensitiveRequestParameter(name, inQuery: true));
        Assert.False(SensitiveNames.IsSensitiveRequestParameter(name));
        Assert.False(SensitiveNames.IsSensitive(name));
    }
}
