using System.Text;
using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Security.Keystore;
using Android.Webkit;
using AndroidX.Core.Content;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace TauSharp.Mobile.Droid;

internal sealed class AndroidPhone(Context context) : IPhonePlatform
{
    private const string Store = "AndroidKeyStore", KeyName = "computer", Entry = "computer";
    private const int NonceLength = 12, TagBits = 128;

    /// <summary>The name that the user gave the phone, or else its model.</summary>
    public string Name => Settings.Global.GetString(context.ContentResolver, Settings.Global.DeviceName) is { Length: > 0 } name ? name : Build.Model ?? "Android phone";

    // ---- The saved computer ----

    private ISharedPreferences Saved => context.GetSharedPreferences("TauSharp", FileCreationMode.Private)!;

    public string? Load()
    {
        if (Saved.GetString(Entry, null) is not { } text) return null;
        try
        {
            var data = Convert.FromBase64String(text);
            var cipher = NewCipher();
            cipher.Init(CipherMode.DecryptMode, FindKey(), new GCMParameterSpec(TagBits, data, 0, NonceLength));
            return Encoding.UTF8.GetString(cipher.DoFinal(data, NonceLength, data.Length - NonceLength)!);
        }
        // Android can lose the key, for example after a repair. The phone needs a new code then.
        catch (Exception e) when (e is GeneralSecurityException or Java.Lang.RuntimeException or FormatException or ArgumentException) { return null; }
    }

    /// <summary>What is saved can be read only with a key that never leaves the Android Keystore of this phone.</summary>
    public void Save(string? secret)
    {
        using var edit = Saved.Edit()!;
        if (secret is null) edit.Remove(Entry);
        else
            try
            {
                var cipher = NewCipher();
                cipher.Init(CipherMode.EncryptMode, FindKey() ?? NewKey());
                edit.PutString(Entry, Convert.ToBase64String([.. cipher.GetIV()!, .. cipher.DoFinal(Encoding.UTF8.GetBytes(secret))!]));
            }
            catch (Exception e) when (e is GeneralSecurityException or Java.Lang.RuntimeException) { edit.Remove(Entry); Android.Util.Log.Warn("TauSharp", $"The keystore refused the computer: {e}"); }
        edit.Commit();
    }

    private static Cipher NewCipher() => Cipher.GetInstance("AES/GCM/NoPadding")!;

    private static IKey? FindKey()
    {
        var store = KeyStore.GetInstance(Store)!;
        store.Load(null);
        return store.GetKey(KeyName, null);
    }

    private static IKey NewKey()
    {
        var maker = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Store)!;
        maker.Init(new KeyGenParameterSpec.Builder(KeyName, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt).SetBlockModes(KeyProperties.BlockModeGcm)!.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!.SetKeySize(256)!.Build());
        return maker.GenerateKey()!;
    }

    // ---- The local network ----

    public bool MayUseNetwork => !OperatingSystem.IsAndroidVersionAtLeast(37) || context.CheckSelfPermission(Android.Manifest.Permission.AccessLocalNetwork) == Android.Content.PM.Permission.Granted;

    public Task AskForNetworkAsync() => OperatingSystem.IsAndroidVersionAtLeast(37) && !MayUseNetwork && MainActivity.Current is { } screen ? screen.AskForNetworkAsync() : Task.CompletedTask;

    // ---- Files ----

    public string FileFolder => Path.Combine(context.CacheDir!.AbsolutePath, "files");

    /// <summary>Opens the file in the app that the user has for it. Without one, the user can still send it somewhere.</summary>
    public void Show(string path)
    {
        var (file, type) = Give(path);
        var view = new Intent(Intent.ActionView).SetDataAndType(file, type)!.AddFlags(ActivityFlags.GrantReadUriPermission);
        try { MainActivity.Current?.StartActivity(view); }
        catch (ActivityNotFoundException) { Share(path); }
    }

    public void Share(string path)
    {
        var (file, type) = Give(path);
        var send = new Intent(Intent.ActionSend).SetType(type)!.PutExtra(Intent.ExtraStream, file)!.AddFlags(ActivityFlags.GrantReadUriPermission);
        // The list of apps shows a preview, and may read the file only because of this.
        send.ClipData = ClipData.NewRawUri((string?)null, file);
        MainActivity.Current?.StartActivity(Intent.CreateChooser(send, (string?)null));
    }

    private (Android.Net.Uri File, string Type) Give(string path)
    {
        var type = MimeTypeMap.Singleton!.GetMimeTypeFromExtension(Path.GetExtension(path).TrimStart('.').ToLowerInvariant());
        return (FileProvider.GetUriForFile(context, "com.berezhnyk.tausharp.files", new Java.IO.File(path))!, type ?? "application/octet-stream");
    }
}
