using System;
using System.IO;

/// <summary>
/// License key lookup, in order:
///   1. APRYSE_LICENSE_KEY environment variable
///   2. license-key.txt next to the exe (how the evaluation kit ships)
///   3. interactive prompt (only when running in a console)
/// Never commit keys to source control. Trial keys: https://dev.apryse.com
/// </summary>
public static class PDFTronLicense
{
    static string _key;

    public static string Key
    {
        get
        {
            if (_key != null) return _key;

            string key = Environment.GetEnvironmentVariable("APRYSE_LICENSE_KEY");

            if (string.IsNullOrWhiteSpace(key))
            {
                string file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "license-key.txt");
                if (File.Exists(file)) key = File.ReadAllText(file);
            }

            if (string.IsNullOrWhiteSpace(key) && Environment.UserInteractive && !Console.IsInputRedirected)
            {
                Console.Write("Apryse license key (get a free trial key at https://dev.apryse.com): ");
                key = Console.ReadLine();
            }

            if (string.IsNullOrWhiteSpace(key))
                throw new Exception("No Apryse license key. Set APRYSE_LICENSE_KEY or put the key in license-key.txt next to the exe.");
            return _key = key.Trim();
        }
    }
}
