using System.Diagnostics;
using System.Security.Cryptography;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test
{
    /// <summary>
    /// Covers the token-storage-at-rest fix: the AES-256-GCM key must be derived from a stable key file next
    /// to the account file (not the per-container hostname/socket secret), and an undecryptable stored token
    /// must self-heal into a fresh login instead of aborting <see cref="XboxAccountManager.LoadFromFile"/> with
    /// an uncaught <see cref="CryptographicException"/>. Uses the real <see cref="AppConfig.ConfigDir"/> since
    /// neither AppConfig nor XboxAccountManager accept a path override; storage.key and the account file are
    /// deleted before/after every test so runs don't collide with each other or leave residue.
    /// </summary>
    [Collection("XboxAccountFile")]
    public sealed class TokenStorageEncryptionTests : IDisposable
    {
        private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

        public TokenStorageEncryptionTests()
        {
            DeleteTestFiles();
        }

        public void Dispose()
        {
            DeleteTestFiles();
        }

        private static void DeleteTestFiles()
        {
            if (File.Exists(KeyPath))
            {
                File.Delete(KeyPath);
            }
            if (File.Exists(AccountPath))
            {
                File.Delete(AccountPath);
            }
        }

        [Fact]
        public void Encrypt_ThenDecrypt_WithStableKeyFile_RoundTrips()
        {
            const string plaintext = "{\"refreshToken\":\"abc123\"}";

            var encrypted = TokenStorageEncryption.Encrypt(plaintext);
            var decrypted = TokenStorageEncryption.Decrypt(encrypted);

            Assert.Equal(plaintext, decrypted);
            Assert.True(File.Exists(KeyPath), "Encrypt should have created storage.key on first use.");
        }

        [Fact]
        public void EncryptDecrypt_WrongLengthKeyFile_RegeneratesValidKey()
        {
            // Simulates a torn/partial write (valid Base64, wrong length) - before the length
            // validation hardening, this would be silently accepted as short/malformed HKDF input key
            // material forever instead of being detected and regenerated.
            var shortKey = new byte[16];
            RandomNumberGenerator.Fill(shortKey);
            File.WriteAllText(KeyPath, Convert.ToBase64String(shortKey));

            var encrypted = TokenStorageEncryption.Encrypt("{\"refreshToken\":\"abc123\"}");
            var decrypted = TokenStorageEncryption.Decrypt(encrypted);

            Assert.Equal("{\"refreshToken\":\"abc123\"}", decrypted);
            var regenerated = Convert.FromBase64String(File.ReadAllText(KeyPath).Trim());
            Assert.Equal(32, regenerated.Length);
        }

        [Fact]
        public void EncryptDecrypt_BrokenKeyFileLongerThanAKey_IsCutToTheNewKey()
        {
            File.WriteAllText(KeyPath, new string('!', 200));

            string encrypted = TokenStorageEncryption.Encrypt("hello-world");

            Assert.Equal("hello-world", TokenStorageEncryption.Decrypt(encrypted));
            Assert.Equal(32, Convert.FromBase64String(File.ReadAllText(KeyPath)).Length);
        }

        [Fact]
        public async Task Encrypt_TwoSavesMeetABrokenKeyFile_EachSavedLoginDecrypts()
        {
            int saves = 0;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                File.WriteAllText(KeyPath, "broken");
                using var start = new Barrier(2);
                string?[] saved = await Task.WhenAll(Enumerable.Range(0, 2).Select(login => Task.Factory.StartNew(() =>
                {
                    start.SignalAndWait();
                    try { return TokenStorageEncryption.Encrypt("login-" + login); }
                    // Each save can refuse the other the file; a refused save stores nothing.
                    catch (Exception ex) when (ex is IOException or InvalidOperationException) { return null; }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

                for (int login = 0; login < saved.Length; login++)
                {
                    if (saved[login] is not string encrypted) { continue; }
                    saves++;
                    Assert.Equal("login-" + login, TokenStorageEncryption.Decrypt(encrypted));
                }
            }
            Assert.NotEqual(0, saves);
        }

        // A process that deleted the file here could delete the key the other process is about to put in it.
        [Fact]
        public void Encrypt_BrokenKeyFileHeldByAnotherReader_IsNotDeleted()
        {
            File.WriteAllText(KeyPath, "broken");
            using (new FileStream(KeyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Throws<InvalidOperationException>(() => TokenStorageEncryption.Encrypt("hello-world"));
                Assert.Equal("broken", File.ReadAllText(KeyPath));
            }

            Assert.Equal("hello-world", TokenStorageEncryption.Decrypt(TokenStorageEncryption.Encrypt("hello-world")));
        }

        [Fact]
        public void Encrypt_KeyFileRefusedPastEveryRead_ThrowsAndKeepsTheKey()
        {
            string encrypted = TokenStorageEncryption.Encrypt("hello-world");
            string key = File.ReadAllText(KeyPath);
            using (new FileStream(KeyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => TokenStorageEncryption.Encrypt("another"));
            }

            Assert.Equal(key, File.ReadAllText(KeyPath));
            Assert.Equal("hello-world", TokenStorageEncryption.Decrypt(encrypted));
        }

        // Another container that only reads the broken file refuses the replace for that moment, and writes nothing itself.
        [Theory]
        [InlineData(1)]
        [InlineData(5)]
        public void Encrypt_BrokenKeyFileRefusedAtFirst_IsReplacedByALaterTry(int refusals)
        {
            File.WriteAllText(KeyPath, "broken");
            Func<string, FileMode, FileStream> open = RefuseReplaces(refusals);
            string encrypted;
            try { encrypted = TokenStorageEncryption.Encrypt("hello-world"); }
            finally { TokenStorageEncryption.OpenKeyFile = open; }

            Assert.Equal("hello-world", TokenStorageEncryption.Decrypt(encrypted));
            byte[] key = Convert.FromBase64String(File.ReadAllText(KeyPath));
            Assert.Equal(32, key.Length);
            // A key of zeros would decrypt its own login too.
            Assert.Contains(key, part => part != 0);
        }

        [Fact]
        public async Task Encrypt_TwoSavesRefusedTheBrokenKeyFile_EndWithOneKeyAsync()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                File.WriteAllText(KeyPath, "broken");
                using var start = new Barrier(2);
                Func<string, FileMode, FileStream> open = RefuseReplaces(2);
                string[] saved;
                try
                {
                    saved = await Task.WhenAll(Enumerable.Range(0, 2).Select(login => Task.Factory.StartNew(() =>
                    {
                        start.SignalAndWait();
                        return TokenStorageEncryption.Encrypt("login-" + login);
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
                }
                finally { TokenStorageEncryption.OpenKeyFile = open; }

                Assert.Equal(["login-0", "login-1"], saved.Select(TokenStorageEncryption.Decrypt));
            }
        }

        [Fact]
        public void Encrypt_BrokenKeyFileThatIsNeverWritable_FailsWithinASecondAndKeepsTheFile()
        {
            File.WriteAllText(KeyPath, "broken");
            Func<string, FileMode, FileStream> open = RefuseReplaces(int.MaxValue);
            Stopwatch tried = Stopwatch.StartNew();
            try { Assert.Throws<InvalidOperationException>(() => TokenStorageEncryption.Encrypt("hello-world")); }
            finally { TokenStorageEncryption.OpenKeyFile = open; }

            Assert.True(tried.ElapsedMilliseconds < 1000, $"the save gave up after {tried.ElapsedMilliseconds} ms");
            Assert.Equal("broken", File.ReadAllText(KeyPath));
        }

        // Refuses the first opens of a key file that exists. Returns the open a test has to put back.
        private static Func<string, FileMode, FileStream> RefuseReplaces(int count)
        {
            Func<string, FileMode, FileStream> open = TokenStorageEncryption.OpenKeyFile;
            int asked = 0;
            TokenStorageEncryption.OpenKeyFile = (path, mode) => mode == FileMode.Open && Interlocked.Increment(ref asked) <= count
                ? throw new IOException("The key file is in use.")
                : open(path, mode);
            return open;
        }

        [Fact]
        public void LoadFromFile_KeyFileRotated_ReturnsFreshManagerAndKeepsTheAccountFile()
        {
            var encrypted = TokenStorageEncryption.Encrypt("{\"refreshToken\":\"abc123\"}");
            File.WriteAllText(AccountPath, encrypted);

            // Rotate the key file to simulate a lost/regenerated key - the stored blob can no longer decrypt
            // under the new key, mirroring what happens today when a container is recreated.
            var rotatedKey = new byte[32];
            RandomNumberGenerator.Fill(rotatedKey);
            File.WriteAllText(KeyPath, Convert.ToBase64String(rotatedKey));

            var manager = XboxAccountManager.LoadFromFile(AnsiConsole.Console, new NullXboxAuthProvider());

            Assert.Null(manager.Account);
            // Without its file the login would count as signed out in every other container.
            Assert.Equal(encrypted, File.ReadAllText(AccountPath));
        }

        [Fact]
        public void LoadFromFile_LegacyPoisonedBlob_ReturnsFreshManagerAndKeepsTheAccountFile()
        {
            // An "ENC:"-prefixed blob that no key derived by this process can decrypt (random ciphertext/tag).
            // Against the pre-fix code (unguarded TokenStorageEncryption.Decrypt in LoadFromFile) this throws
            // CryptographicException and aborts XboxAccountManager construction - this test fails until the
            // catch(CryptographicException) guard is in place.
            var garbage = new byte[64];
            RandomNumberGenerator.Fill(garbage);
            File.WriteAllText(AccountPath, "ENC:" + Convert.ToBase64String(garbage));

            var manager = XboxAccountManager.LoadFromFile(AnsiConsole.Console, new NullXboxAuthProvider());

            Assert.Null(manager.Account);
            Assert.Equal("ENC:" + Convert.ToBase64String(garbage), File.ReadAllText(AccountPath));
        }

        private sealed class NullXboxAuthProvider : IXboxAuthProvider
        {
            public Task PresentDeviceCodeAsync(string userCode, string verificationUri, string? reasonCode, CancellationToken cancellationToken = default)
                => Task.CompletedTask;

            public void CancelPendingRequest()
            {
            }
        }
    }
}
