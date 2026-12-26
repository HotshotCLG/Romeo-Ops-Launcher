namespace RomeoOps.Installer;

public static class ModdedAnomaly
{
    // Stock 1.5.3 fsgame.ltx plus the MCM log directory mapping.
    private const string McmConfig = "5750e35aac2a9ad43235c792a047e7542ccd03c8d94ee1566398205af7b83eb1";
    // SHA-256 of GAMMA modpack_patches/bin and the pinned xrRazom 1.6 Slim payload.
    private static readonly Dictionary<string, (string Gamma, string Xr)> Engines = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"bin\AnomalyDX10.exe"] = ("25793f7beeffc204d16d68fd5d843a52b49a267b1556c1a6eecef9abae32e035", "a184dfb85ec5ef22cc762651a69ff8dfd2f2cdc822472180023662896e8d80ed"),
        [@"bin\AnomalyDX10AVX.exe"] = ("32ceb74aabdc6e5165d277b3dffd5a0c71faa4276cc3687e6d5c7803446bb20c", "5832b82f30830ea00c0c0d79e074c08b7835fa6db668a364eede81bacaa1853e"),
        [@"bin\AnomalyDX11.exe"] = ("a23aed1c66d4c5acb9d6d3bf7027dfcfcf9a924a7a5a450da9d84c57cf7da528", "74cf2624c130311053ff6dee0733716f8a57b635e487064382151388b8ff74cd"),
        [@"bin\AnomalyDX11AVX.exe"] = ("ade57887f93ca95e9398da60b374035b50e4c38295b9802a6f89bc33a0394bc6", "3e75be1af16465112de481ef2cc13470aa6f3dc78d5517f1f86aa91c4da1057a"),
        [@"bin\AnomalyDX8.exe"] = ("8aead598b0707fc8fc542798766100a3d69bb7691a42b6a725e7998daf22ad86", "95c686d91426bd37b8b4017ba8f821dd8d53e03136e87b2940f1c55c609cacb3"),
        [@"bin\AnomalyDX8AVX.exe"] = ("3a1d730a253249539e953c7248e5c0f83a7177a9adbbe92073df2ae33dcd3eea", "84a3e6fa749d1542fc55c12ed85d70d8885eb251cdaa7af20325966ae26a334f"),
        [@"bin\AnomalyDX9.exe"] = ("c3c728a80c395af8221f11775094e22ad8f4a48782c1958811bef3c1d62cab92", "05a5d85b28073fb4b02c3eea6a3b53cec5843cc9ba3464856a2ee0c219a8e2ed"),
        [@"bin\AnomalyDX9AVX.exe"] = ("fd12fb9a18ce156839af75ae2419114800ad52d6e47336d5edcb725732f2b522", "b5eed7e1ae638b65b5c42cd35b3c34618bd7d7a443c8b8503a25a401e5042c28"),
    };

    public static bool KnownOverlay(string anomaly, string path, bool coop)
    {
        string relative = Path.GetRelativePath(anomaly, path);
        string expected;
        if (relative.Equals("fsgame.ltx", StringComparison.OrdinalIgnoreCase)) expected = McmConfig;
        else if (Engines.TryGetValue(relative, out var hashes)) expected = coop ? hashes.Xr : hashes.Gamma;
        else return false;
        return File.Exists(path) && FileHasher.Compute(path, "SHA256").Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
}
