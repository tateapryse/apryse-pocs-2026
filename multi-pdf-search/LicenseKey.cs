using System;

/// <summary>
/// License key is read from the APRYSE_LICENSE_KEY environment variable – never commit keys to this repo.
/// Get a trial key at https://dev.apryse.com
/// </summary>
public static class PDFTronLicense
{
    public static string Key
    {
        get
        {
            string key = Environment.GetEnvironmentVariable("APRYSE_LICENSE_KEY");
            if (string.IsNullOrWhiteSpace(key))
                throw new Exception("Set the APRYSE_LICENSE_KEY environment variable to your Apryse license key.");
            return key.Trim();
        }
    }
}
