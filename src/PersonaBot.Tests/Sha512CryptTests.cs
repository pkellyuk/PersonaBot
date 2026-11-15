using PersonaBot;
using Xunit;

/// <summary>Linux's SHA-512 crypt: the expected hashes come from OpenSSL 1.1.1s ("openssl passwd -6 -salt …"), and the first is also Drepper's published test vector.</summary>
public sealed class Sha512CryptTests
{
    [Theory]
    [InlineData("Hello world!", "$6$saltstring", "$6$saltstring$svn8UoSVapNtMuq1ukKS4tPQd8iKwSMHWjl/O817G3uBnIFNjnQJuesI68u4OTLiBFdcbYEdFCoEOfaS35inz1")]
    // Salts are cut to 16 characters.
    [InlineData("Hello world!", "$6$saltstringsaltstring", "$6$saltstringsaltst$e.3mR68CqZEpesEX1HlFZT6sEanSOjM/b5UoDyDo00a8syek2cJldMjrbtKP86.FJvzluVR7nc3DNzelAwTxj.")]
    [InlineData("This is just a test", "$6$toolongsaltstringtoolong", "$6$toolongsaltstrin$lQ8jolhgVRVhY4b5pZKaysCLi0QBxGoNeKQzQ3glMhwllF7oGDZxUhx1yxdYcz/e1JSbq3y6JMxxl8audkUEm0")]
    // Explicit rounds (here the default number) are kept in the result, as crypt(3) does.
    [InlineData("This is just a test", "$6$rounds=5000$toolongsaltstring", "$6$rounds=5000$toolongsaltstrin$lQ8jolhgVRVhY4b5pZKaysCLi0QBxGoNeKQzQ3glMhwllF7oGDZxUhx1yxdYcz/e1JSbq3y6JMxxl8audkUEm0")]
    // UTF-8 passwords (OpenSSL given the UTF-8 bytes on stdin, as a Linux terminal sends them).
    [InlineData("pässwörd", "$6$x", "$6$x$CcOozKa6JVx4D2D8MkLiJrFeNI7WXH.mpgK166.0Klw7xGHTCeLuyZxq45XcTgw97w7RIg7n9epLe.7jp3kKM/")]
    public void MatchesLinux(string password, string setting, string expected)
    {
        Assert.Equal(expected, Sha512Crypt.Hash(password, setting));
        // A full hash used as the setting gives itself back: how a password is checked against /etc/shadow.
        Assert.Equal(expected, Sha512Crypt.Hash(password, expected));
    }

    [Fact]
    public void NewHashesHaveTheirOwnSaltAndLookLikeShadowEntries()
    {
        var first = Sha512Crypt.Hash("correct horse");
        var second = Sha512Crypt.Hash("correct horse");
        Assert.NotEqual(first, second);
        Assert.True(Sha512Crypt.IsHash(first));
        Assert.Equal(first, Sha512Crypt.Hash("correct horse", first));
        Assert.NotEqual(first, Sha512Crypt.Hash("correct horsf", first));
        Assert.False(Sha512Crypt.IsHash("correct horse"));
        Assert.False(Sha512Crypt.IsHash("$1$abc$def"));
        Assert.Throws<ArgumentException>(() => Sha512Crypt.Hash("x", "$5$salt"));
    }
}
