using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

[InitializeOnLoad]
public class AutoSettings : MonoBehaviour
{
    private const string PipelineAssetPath =
        "Packages/org.byted.avatar.sdk/Runtime/Settings/PipelineSettings/URP/UniversalRP-ForwardRenderer-LowQuality.asset";
    private const string SettingsPromptShown = "PicoAvatarSDK.AutoSettingsPromptShown";

    static AutoSettings()
    {
        EditorApplication.delayCall += ShowIfNeeded;
    }

    internal static void ShowIfNeeded()
    {
        if (Application.isBatchMode || SessionState.GetBool(SettingsPromptShown, false))
        {
            return;
        }

        if (!PlayerSettings.Android.forceSDCardPermission &&
            PlayerSettings.Android.minSdkVersion >= AndroidSdkVersions.AndroidApiLevel29 &&
            GraphicsSettings.defaultRenderPipeline != null)
        {
            return;
        }

        AutoSDKSettings();
    }

    [MenuItem("AvatarSDK/Auto Setting", false, 5)]
    static void AutoSDKSettings()
    {
        SessionState.SetBool(SettingsPromptShown, true);
        const string androidConfiguration = "This configures the Android player for the Avatar SDK and uses internal storage for writing. Your existing target API setting is preserved.";
        if (EditorUtility.DisplayDialog("Auto Setting",
                androidConfiguration + "\nThe Editor will reopen the project after applying these settings.",
                "Agree", "Cancel") && ApplyProjectSettings())
        {
            EditorApplication.OpenProject(Directory.GetParent(Application.dataPath).FullName);
        }
    }

    private static bool ApplyProjectSettings()
    {
        var pipelineAsset = AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>(PipelineAssetPath);
        if (pipelineAsset == null)
        {
            Debug.LogError($"Avatar SDK Auto Setting could not load the render pipeline asset at {PipelineAssetPath}.");
            return false;
        }

        GraphicsSettings.defaultRenderPipeline = pipelineAsset;
        QualitySettings.renderPipeline = pipelineAsset;
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.OpenGLES3 });
        PlayerSettings.SetNormalMapEncoding(BuildTargetGroup.Android, NormalMapEncoding.XYZ);
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        var minSdkVersion = PlayerSettings.Android.minSdkVersion;
        if (minSdkVersion < AndroidSdkVersions.AndroidApiLevel29)
        {
            minSdkVersion = AndroidSdkVersions.AndroidApiLevel29;
            PlayerSettings.Android.minSdkVersion = minSdkVersion;
        }

        PlayerSettings.Android.forceSDCardPermission = false;

        PlayerSettings.openGLRequireES31 = true;
        PlayerSettings.colorSpace = ColorSpace.Linear;
        AssetDatabase.SaveAssets();
        return true;
    }
}
