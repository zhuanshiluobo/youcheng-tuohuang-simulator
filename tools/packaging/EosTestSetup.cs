using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

internal static class EosTestSetup
{
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    private static bool Matches(string path, Dictionary<string, string> profile, byte[] secret)
    {
        try
        {
            var installed = Json.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            string saved;
            if (installed == null || !installed.TryGetValue("ClientSecretDpapi", out saved)
                || string.IsNullOrEmpty(saved) || saved.Length % 2 != 0)
                return false;
            foreach (var field in profile)
                if (!installed.ContainsKey(field.Key) || installed[field.Key] != field.Value)
                    return false;
            var encrypted = new byte[saved.Length / 2];
            for (int i = 0; i < encrypted.Length; i++)
                encrypted[i] = Convert.ToByte(saved.Substring(2 * i, 2), 16);
            var clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { return clear.SequenceEqual(secret); }
            finally { Array.Clear(clear, 0, clear.Length); }
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (FormatException) { return false; }
        catch (CryptographicException) { return false; }
    }

    private static void Install(string directory)
    {
        Dictionary<string, string> profile;
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("crossplay.json"))
        using (var reader = new StreamReader(stream))
            profile = Json.Deserialize<Dictionary<string, string>>(reader.ReadToEnd());
        var secret = Encoding.Unicode.GetBytes(profile["ClientSecret"]);
        profile.Remove("ClientSecret");
        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "Crossplay-Test.json");
            if (File.Exists(path) && Matches(path, profile, secret))
                return;
            var encrypted = ProtectedData.Protect(secret, null, DataProtectionScope.CurrentUser);
            var installed = new Dictionary<string, string>(profile);
            installed["ClientSecretDpapi"] = BitConverter.ToString(encrypted).Replace("-", "");
            string sibling = path + "." + Guid.NewGuid().ToString("N");
            string temp = sibling + ".tmp";
            try
            {
                File.WriteAllText(temp, Json.Serialize(installed), new UTF8Encoding(false));
                if (!Matches(temp, profile, secret))
                    throw new CryptographicException();
                if (File.Exists(path))
                    File.Replace(temp, path, sibling + ".bak");
                else
                    File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }
        finally { Array.Clear(secret, 0, secret.Length); }
    }

    private static int Main(string[] args)
    {
        if (args.Length != 1 || !Path.IsPathRooted(args[0]))
            return 2;
        try
        {
            using (var mutex = new Mutex(false, @"Local\NoMadCity.EOS.CrossplayTestSetup"))
            {
                try { if (!mutex.WaitOne(TimeSpan.FromSeconds(30))) return 3; }
                catch (AbandonedMutexException) { }
                try { Install(args[0]); }
                finally { mutex.ReleaseMutex(); }
            }
            return 0;
        }
        catch (Exception) { return 1; }
    }
}
