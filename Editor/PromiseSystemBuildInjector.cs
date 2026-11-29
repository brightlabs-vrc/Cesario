#if UNITY_EDITOR
using Cesario.Utilities;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Cesario.Editor
{
    /// <summary>
    /// Ensures every processed scene contains a PromiseSystem so Cesario works
    /// without manual prefab placement. Runs in Play Mode and at build time.
    /// </summary>
    public class PromiseSystemBuildInjector : IProcessSceneWithReport
    {
        private const string PrefabPath = "Packages/com.brightlabs.cesario/Runtime/Prefabs/PromiseSystem.prefab";

        // Run early so other preprocessors/consumers can find the system.
        public int callbackOrder => -100;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            PromiseFactory existingFactory = FindPromiseFactory(scene);
            if (existingFactory != null)
            {
                ValidateExistingPromiseSystem(scene, existingFactory);
                return;
            }

            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            if (prefab == null)
            {
                Debug.LogError($"[Cesario] PromiseSystemBuildInjector could not load prefab at '{PrefabPath}'. Cesario promises will not work in scene '{scene.name}'.");
                return;
            }

            GameObject instance = PrefabUtility.InstantiatePrefab(prefab, scene) as GameObject;
            if (instance == null)
            {
                Debug.LogError($"[Cesario] PromiseSystemBuildInjector failed to instantiate '{PrefabPath}' in scene '{scene.name}'.");
                return;
            }

            instance.name = "PromiseSystem";

            PromiseFactory factory = instance.GetComponentInChildren<PromiseFactory>(true);
            PromiseDelayRunner delayRunner = instance.GetComponentInChildren<PromiseDelayRunner>(true);
            PromiseScheduler scheduler = instance.GetComponentInChildren<PromiseScheduler>(true);
            if (factory == null || delayRunner == null || scheduler == null)
            {
                Debug.LogError($"[Cesario] Injected PromiseSystem is missing required components in scene '{scene.name}' (Factory={factory != null}, DelayRunner={delayRunner != null}, Scheduler={scheduler != null}).");
                return;
            }

            Debug.Log($"[Cesario] Injected PromiseSystem into scene '{scene.name}'.");
        }

        private static PromiseFactory FindPromiseFactory(Scene scene)
        {
            GameObject[] roots = scene.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                if (roots[i] == null) continue;
                PromiseFactory factory = roots[i].GetComponentInChildren<PromiseFactory>(true);
                if (factory != null) return factory;
            }

            return null;
        }

        private static void ValidateExistingPromiseSystem(Scene scene, PromiseFactory factory)
        {
            GameObject root = factory.transform.root != null ? factory.transform.root.gameObject : factory.gameObject;
            PromiseDelayRunner delayRunner = root.GetComponentInChildren<PromiseDelayRunner>(true);
            PromiseScheduler scheduler = root.GetComponentInChildren<PromiseScheduler>(true);
            if (delayRunner == null || scheduler == null || factory.PromisePrefab == null || factory.CombinatorPrefab == null || factory.Scheduler == null)
            {
                Debug.LogError($"[Cesario] Existing PromiseSystem in scene '{scene.name}' is incomplete (DelayRunner={delayRunner != null}, Scheduler={scheduler != null}, PromisePrefab={factory.PromisePrefab != null}, CombinatorPrefab={factory.CombinatorPrefab != null}, FactoryScheduler={factory.Scheduler != null}). Use the canonical PromiseSystem prefab.");
            }
        }
    }
}
#endif
