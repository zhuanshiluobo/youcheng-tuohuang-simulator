#if YC_EOS_ACCEPTANCE
using System;
using System.IO;

namespace YC.PlayerJourney
{
    public static class EosAcceptanceRun
    {
        public static readonly string Root = GetRoot();

        private static string GetRoot()
        {
            const string prefix = "--yc-eos-acceptance=";
            foreach (var argument in Environment.GetCommandLineArgs())
                if (argument.StartsWith(prefix, StringComparison.Ordinal) &&
                    Guid.TryParseExact(argument.Substring(prefix.Length), "N", out var id))
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "NoMadCity", "EosLab", "ReleaseChecks", id.ToString("N"));
            return null;
        }
    }
}
#endif
