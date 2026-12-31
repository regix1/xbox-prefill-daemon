using System.Security.Cryptography;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// The key file is broken, and another container uses it at the moment this one wants to replace it. The key is replaced a
/// moment later, and every container ends with the same one.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class BrokenKeyFileTests : IDisposable
{
    private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private static readonly string[] BrokenKeys = ["", "not a key", Convert.ToBase64String(new byte[16])];

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly Func<string, FileMode, FileStream> _open = TokenStorageEncryption.OpenKeyFile;
    private int _tries;

    public void Dispose()
    {
        TokenStorageEncryption.OpenKeyFile = _open;
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(3, true)]
    [InlineData(3, false)]
    public void AKeyThatCannotBeReplacedAtFirstIsReplacedLater(int refusedTries, bool inUse)
    {
        foreach (string broken in BrokenKeys)
        {
            File.WriteAllText(KeyPath, broken);
            Refuse(refusedTries, inUse);

            string? encrypted = null;
            Exception? failure = Record.Exception(() => encrypted = TokenStorageEncryption.Encrypt("a login"));

            Assert.True(failure is null, $"the broken key '{broken}' was not replaced: {failure?.Message}");
            Assert.True(_tries > refusedTries, $"the key was opened {_tries} times");
            Assert.Equal("a login", TokenStorageEncryption.Decrypt(encrypted!));
            Assert.Equal(32, Convert.FromBase64String(File.ReadAllText(KeyPath)).Length);
        }
    }

    [Fact]
    public async Task ASignInWithABrokenKeyIsSavedAsync()
    {
        File.WriteAllText(KeyPath, BrokenKeys[0]);
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        Refuse(1, inUse: true);

        Exception? failure = await Record.ExceptionAsync(() => account.ImportAndLoginAsync(_xbox.Handover("n"), ""));

        Assert.True(failure is null, $"Microsoft accepted the sign-in, and it ended with {failure?.GetType().Name}: {failure?.Message}");
        lock (XboxAccountManager.StoreLock) { XboxAccountManager.ForgetSignIns(); }
        Assert.Equal("n.1.2", SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken);
    }

    // Each thread stands for a container, and the first try of each one meets the other. None of them may end with a key
    // that the others do not have.
    [Fact]
    public void ContainersThatReplaceTheKeyAtOnceShareOneKey()
    {
        const int Containers = 2;
        var wrong = new List<string>();
        for (int repeat = 0; repeat < 30; repeat++)
        {
            File.WriteAllText(KeyPath, BrokenKeys[repeat % BrokenKeys.Length]);
            var met = new HashSet<int>();
            TokenStorageEncryption.OpenKeyFile = (path, mode) =>
            {
                lock (met)
                {
                    if (met.Add(Environment.CurrentManagedThreadId)) { throw new IOException("The file is used by another process."); }
                }
                return _open(path, mode);
            };
            using var together = new Barrier(Containers);
            string?[] texts = new string?[Containers];
            Exception?[] failures = new Exception?[Containers];
            Thread[] containers = Enumerable.Range(0, Containers).Select(number => new Thread(() =>
            {
                together.SignalAndWait();
                failures[number] = Record.Exception(() => texts[number] = TokenStorageEncryption.Encrypt($"login {number}"));
            })).ToArray();
            foreach (Thread container in containers) { container.Start(); }
            foreach (Thread container in containers) { container.Join(); }

            for (int number = 0; number < Containers; number++)
            {
                if (failures[number] is { } failure) { wrong.Add($"repeat {repeat}, container {number}: {failure.Message}"); }
                else if (Record.Exception(() => Assert.Equal($"login {number}", TokenStorageEncryption.Decrypt(texts[number]!))) is { } unreadable)
                {
                    wrong.Add($"repeat {repeat}: the login of container {number} cannot be read with the key in the file ({unreadable.GetType().Name})");
                }
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // Passes with the released daemon too: a file that never lets itself be written stays, and so does a good key.
    [Fact]
    public void AKeyThatCanNeverBeReplacedStaysInItsFile()
    {
        string good = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        foreach (string content in BrokenKeys.Append(good))
        {
            File.WriteAllText(KeyPath, content);
            Refuse(int.MaxValue, inUse: false);

            Exception? failure = Record.Exception(() => TokenStorageEncryption.Encrypt("a login"));

            Assert.Equal(content == good, failure is null);
            Assert.Equal(content, File.ReadAllText(KeyPath));
        }
    }

    private void Refuse(int tries, bool inUse)
    {
        _tries = 0;
        TokenStorageEncryption.OpenKeyFile = (path, mode) =>
        {
            if (++_tries > tries) { return _open(path, mode); }
            // A missing file cannot be made while the broken one is there, whoever may write it.
            if (inUse || mode == FileMode.CreateNew) { throw new IOException("The file is used by another process."); }
            throw new UnauthorizedAccessException("Access to the path is denied.");
        };
    }
}
