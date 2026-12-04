using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PhantasmaPhoenix.Unity.Core.Logging;
using Poltergeist.Wallet;
using UnityEngine;
using UnityEngine.Networking;

// Tells the user about a new version, on desktop only. It compares the newest release tag on
// GitHub with the running build and offers to open the releases page. Mobile builds update through
// their stores, so this check is left out of them.
public class UpdateChecker : MonoBehaviour
{
    public string githubOwner = "phantasma-io"; // Your GitHub username
    public string githubRepo = "PoltergeistLite"; // Your repository name

    private static string URL = "";

    public static string UPDATE_URL => URL;

    private void Start()
    {
#if !UNITY_ANDROID && !UNITY_IOS
        URL = $"https://github.com/{githubOwner}/{githubRepo}/releases/latest";
        CheckForUpdatesAsync().Forget(e => Log.WriteWarning($"Update check failed: {e}"));
#endif
    }

    // Reads the release tag from the GitHub API. It used to be read out of the HTML of the
    // releases page. That pattern depended on GitHub's markup, and when the markup changed it
    // stopped matching without any error, so the check found nothing at all.
    private async Task CheckForUpdatesAsync()
    {
        var apiUrl = $"https://api.github.com/repos/{githubOwner}/{githubRepo}/releases/latest";

        // This uses UnityWebRequest and not the REST helper of the SDK. The GitHub API refuses a
        // request that carries no User-Agent header, and the SDK client does not send one.
        using var request = UnityWebRequest.Get(apiUrl);
        request.SetRequestHeader("User-Agent", "PoltergeistLite");
        request.SetRequestHeader("Accept", "application/vnd.github+json");
        await SendRequestAsync(request);

        if (request.result != UnityWebRequest.Result.Success)
        {
            Log.WriteWarning($"Update check failed: {request.error}");
            return;
        }

        string tagName;
        try
        {
            tagName = JObject.Parse(request.downloadHandler.text)?.Value<string>("tag_name");
        }
        catch (Exception e)
        {
            Log.WriteWarning($"Update check: cannot parse the release info: {e.Message}");
            return;
        }

        if (string.IsNullOrWhiteSpace(tagName))
        {
            Log.WriteWarning("Update check: the latest release carries no tag name.");
            return;
        }

        var latestText = tagName.TrimStart('v', 'V');
        var currentText = Application.version.TrimStart('v', 'V');

        // A tag does not have to look like a version number. A tag chosen for decoration must not
        // break the check.
        if (!Version.TryParse(latestText, out var latestVersion) || !Version.TryParse(currentText, out var currentVersion))
        {
            Log.WriteWarning($"Update check: cannot compare versions '{tagName}' vs '{Application.version}'.");
            return;
        }

        if (latestVersion > currentVersion)
        {
            var message =
                $"A new version {latestText} of the wallet is available (you have {currentText}). Please update the wallet.\n\n{URL}";
            ShowUpdatePromptAsync(message).Forget(e => Log.WriteWarning($"Update prompt failed: {e}"));
        }
    }

    // Lets a UnityWebRequest be awaited. It finishes on the main thread, the same way
    // NftImages.SendRequestAsync does.
    private static Task SendRequestAsync(UnityWebRequest request)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        request.SendWebRequest().completed += _ => UnityTaskRunner.PostToMainThread(() => tcs.TrySetResult(true));
        return tcs.Task;
    }

    private static async Task ShowUpdatePromptAsync(string message)
    {
        var ui = WalletUiBridge.Current;
        if (ui == null)
        {
            WalletApplicationContext.Instance.Messages.Push(message, "Update Available", MessageKind.Default);
            return;
        }

        var open = await ui.ConfirmAsync("Update Available", message, "Open", "Later");
        if (open)
        {
            Application.OpenURL(UPDATE_URL);
        }
    }
}
