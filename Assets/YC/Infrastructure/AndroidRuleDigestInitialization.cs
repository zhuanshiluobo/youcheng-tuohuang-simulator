#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace YC.Infrastructure
{
    internal static class AndroidRuleDigestInitialization
    {
#if ENABLE_IL2CPP
        [DllImport("__Internal")] private static extern int YC_RuleDigest_BindVM(IntPtr vm);
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void BindVirtualMachine()
        {
            Screen.sleepTimeout = SleepTimeout.NeverSleep;
#if ENABLE_IL2CPP
            YC_RuleDigest_BindVM(AndroidJNI.GetJavaVM());
#endif
        }
    }
}
#endif
