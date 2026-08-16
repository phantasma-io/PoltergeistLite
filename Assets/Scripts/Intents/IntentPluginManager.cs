using UnityEngine;

// Connects the wallet to the Android intent plugin. The GameObject this sits on is called
// "MainActivity", and the plugin calls back into it by that name, through
// UnityPlayer.UnitySendMessage("MainActivity", ...).
// The name of the object and the names of the public methods below are therefore part of the
// agreement with the plugin. Do not rename them without changing
// AndroidPlugin/.../MainActivity.java as well.
public class IntentPluginManager : MonoBehaviour
{
    public static IntentPluginManager Instance { get; private set; }
#if UNITY_ANDROID
    [SerializeField] private string PluginName = "com.phantasma.poltergeistmodule.MainActivity";
    private AndroidJavaObject _PluginInstance;
#endif

    private void Awake()
    {
        Instance = this;
    }

    void Start()
    {
#if UNITY_ANDROID
        InitializePlugin(PluginName);
#endif
    }

    private void InitializePlugin(string pluginName)
    {
#if UNITY_ANDROID
        try
        {
            // The constructor throws when the class is not there, and it never returns null. The
            // old check for null could therefore never run, and this catch takes its place.
            _PluginInstance = new AndroidJavaObject(pluginName);
        }
        catch (System.Exception e)
        {
            Debug.LogError($"Error loading Android intent plugin '{pluginName}': {e.Message}");
        }
#endif
    }

    // Called by name from the Android plugin, through UnitySendMessage, when an intent asks for the
    // wallet to open. What it carries is only written to the log today. Transactions go through
    // OnIntentCall.
    public void CallMethodByName(string msg)
    {
#if UNITY_ANDROID
        Debug.Log("Unity-PG" + $" test->{msg}");
#endif
    }

    public void ReturnMessage(string msg)
    {
#if UNITY_ANDROID
        if (_PluginInstance == null)
        {
            Debug.LogError("Cannot answer the Android intent: the plugin failed to load.");
            return;
        }

        _PluginInstance.Call("ReturnMessage", msg);
#endif
    }
}
