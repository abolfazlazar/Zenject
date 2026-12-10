using System;
using System.Collections.Generic;
using System.Linq;
using ModestTree;
using ModestTree.Util;
#if !NOT_UNITY3D
using UnityEngine.SceneManagement;
using UnityEngine;
#endif

namespace Zenject.Internal
{
    public static class ZenUtilInternal
    {
#if UNITY_EDITOR
        static GameObject _disabledIndestructibleGameObject;
#endif

#if UNITY_EDITOR
        // Required for disabling domain reload in enter the play mode feature. See: https://docs.unity3d.com/Manual/DomainReloading.html
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStaticValues()
        {
            if (!UnityEditor.EditorSettings.enterPlayModeOptionsEnabled)
            {
                return;
            }
            
            _disabledIndestructibleGameObject = null;
            _componentBufferPool.Clear();
        }
#endif
        // Due to the way that Unity overrides the Equals operator,
        // normal null checks such as (x == null) do not always work as
        // expected
        // In those cases you can use this function which will also
        // work with non-unity objects
        public static bool IsNull(object obj)
        {
            if (obj == null || obj.Equals(null))
                return true;
            
#if !NOT_UNITY3D
            // This is very weird but sometimes when you check a component's value to see if it's null or not,
            // the component's null check shows the component is valid but the object is actually destroyed/invalid.
            // So as an additional measure we check for the gameObject as well.
            if (obj is Component c)
                return c.gameObject == null;
#endif

            return false;
        }

#if UNITY_EDITOR
        // This can be useful if you are running code outside unity
        // since in that case you have to make sure to avoid calling anything
        // inside Unity DLLs
        public static bool IsOutsideUnity()
        {
            return AppDomain.CurrentDomain.FriendlyName != "Unity Child Domain";
        }
#endif

        public static bool AreFunctionsEqual(Delegate left, Delegate right)
        {
            return left.Target == right.Target && left.Method() == right.Method();
        }

        // Taken from here:
        // http://stackoverflow.com/questions/28937324/in-c-how-could-i-get-a-classs-inheritance-distance-to-base-class/28937542#28937542
        public static int GetInheritanceDelta(Type derived, Type parent)
        {
            Assert.That(derived.DerivesFromOrEqual(parent));

            if (parent.IsInterface())
            {
                // Not sure if we can calculate this so just return 1
                return 1;
            }

            if (derived == parent)
            {
                return 0;
            }

            int distance = 1;

            Type child = derived;

            while ((child = child.BaseType()) != parent)
            {
                distance++;
            }

            return distance;
        }

#if !NOT_UNITY3D
        public static IEnumerable<SceneContext> GetAllSceneContexts()
        {
            foreach (var scene in UnityUtil.AllLoadedScenes)
            {
                var contexts = scene.GetRootGameObjects()
                    .SelectMany(root => root.GetComponentsInChildren<SceneContext>()).ToList();

                if (contexts.IsEmpty())
                {
                    continue;
                }

                Assert.That(contexts.Count == 1,
                    "Found multiple scene contexts in scene '{0}'", scene.name);

                yield return contexts[0];
            }
        }

        public static void AddStateMachineBehaviourAutoInjectersInScene(Scene scene)
        {
            foreach (var rootObj in GetRootGameObjects(scene))
            {
                if (rootObj != null)
                {
                    AddStateMachineBehaviourAutoInjectersUnderGameObject(rootObj);
                }
            }
        }

        // The StateMachineBehaviour's cannot be retrieved until after the Start() method so we
        // need to use ZenjectStateMachineBehaviourAutoInjecter to do the injection at that
        // time for us
        // Note: the GetInjectableMonoBehaviours* methods below do this too, in the same walk of
        // the hierarchy, so you only need to call this for a subtree you do not search
        public static void AddStateMachineBehaviourAutoInjectersUnderGameObject(GameObject root)
        {
#if ZEN_INTERNAL_PROFILING
            using (ProfileTimers.CreateTimedBlock("Searching Hierarchy"))
#endif
            {
                BeginSearch();
                try
                {
                    SearchHierarchy(root, null);
                }
                finally
                {
                    EndSearch();
                }
            }
        }

        public static void GetInjectableMonoBehavioursInScene(
            Scene scene, List<MonoBehaviour> monoBehaviours)
        {
#if ZEN_INTERNAL_PROFILING
            using (ProfileTimers.CreateTimedBlock("Searching Hierarchy"))
#endif
            {
                BeginSearch();
                try
                {
                    foreach (var rootObj in GetRootGameObjects(scene))
                    {
                        if (rootObj != null)
                        {
                            SearchHierarchy(rootObj, monoBehaviours);
                        }
                    }
                }
                finally
                {
                    EndSearch();
                }
            }
        }

        // NOTE: This method will not return components that are within a GameObjectContext
        // It returns monobehaviours in a bottom-up order
        // It also adds the state machine behaviour auto injecters in the same walk, so there is
        // no need to call AddStateMachineBehaviourAutoInjectersUnderGameObject first
        public static void GetInjectableMonoBehavioursUnderGameObject(
            GameObject gameObject, List<MonoBehaviour> injectableComponents)
        {
#if ZEN_INTERNAL_PROFILING
            using (ProfileTimers.CreateTimedBlock("Searching Hierarchy"))
#endif
            {
                BeginSearch();
                try
                {
                    SearchHierarchy(gameObject, injectableComponents);
                }
                finally
                {
                    EndSearch();
                }
            }
        }

        // The search reuses these lists instead of allocating a component array for every
        // GameObject in the hierarchy. Each GameObject that is being searched takes one slot, so
        // a search that starts inside another search cannot overwrite the lists of that search.
        static readonly List<List<MonoBehaviour>> _componentBufferPool = new List<List<MonoBehaviour>>();
        static int _componentBufferCursor;
        static int _searchNesting;

        static void BeginSearch()
        {
            if (_searchNesting++ == 0)
            {
                _componentBufferCursor = 0;
            }
        }

        // The buffers are kept so that the next search does not allocate them again, but the
        // component references are dropped so that the last scanned scene can be collected
        static void EndSearch()
        {
            _searchNesting--;

            if (_searchNesting != 0)
            {
                return;
            }

            for (int i = 0; i < _componentBufferPool.Count; i++)
            {
                _componentBufferPool[i].Clear();
            }
        }

        static List<MonoBehaviour> GetComponentBuffer(int slot)
        {
            while (_componentBufferPool.Count <= slot)
            {
                _componentBufferPool.Add(new List<MonoBehaviour>());
            }

            var buffer = _componentBufferPool[slot];
            buffer.Clear();
            return buffer;
        }

        // Does both jobs in one walk of the hierarchy: it adds the state machine behaviour auto
        // injecters, and, when injectableComponents is not null, it fills that list
        static void SearchHierarchy(
            GameObject gameObject, List<MonoBehaviour> injectableComponents)
        {
            if (gameObject == null)
            {
                return;
            }

            var slot = _componentBufferCursor++;

            try
            {
                SearchHierarchyInternal(gameObject, slot, injectableComponents);
            }
            finally
            {
                _componentBufferCursor = slot;
            }
        }

        static void SearchHierarchyInternal(
            GameObject gameObject, int slot, List<MonoBehaviour> injectableComponents)
        {
            var monoBehaviours = GetComponentBuffer(slot);
            gameObject.GetComponents(monoBehaviours);

            var hasAnimator = false;
            var hasAutoInjecter = false;
            MonoBehaviour gameObjectContext = null;

            for (int i = 0; i < monoBehaviours.Count; i++)
            {
                var monoBehaviour = monoBehaviours[i];

                // Can be null for broken component references
                if (monoBehaviour == null)
                {
                    continue;
                }

                if (monoBehaviour is Animator)
                {
                    hasAnimator = true;
                }
                else if (monoBehaviour is ZenjectStateMachineBehaviourAutoInjecter)
                {
                    hasAutoInjecter = true;
                }
                else if (gameObjectContext == null
                         && monoBehaviour.GetType().DerivesFromOrEqual<GameObjectContext>())
                {
                    gameObjectContext = monoBehaviour;
                }
            }

            if (hasAnimator && !hasAutoInjecter)
            {
                gameObject.AddComponent<ZenjectStateMachineBehaviourAutoInjecter>();
            }

            if (gameObjectContext != null)
            {
                // Need to make sure we don't inject on any MonoBehaviour's that are below a GameObjectContext
                // Since that is the responsibility of the GameObjectContext
                // BUT we do want to inject on the GameObjectContext itself
                if (injectableComponents != null)
                {
                    injectableComponents.Add(gameObjectContext);
                }

                return;
            }

            // Recurse first so it adds components bottom up though it shouldn't really matter much
            // because it should always inject in the dependency order
            for (int i = 0; i < gameObject.transform.childCount; i++)
            {
                var child = gameObject.transform.GetChild(i);

                if (child != null)
                {
                    SearchHierarchy(child.gameObject, injectableComponents);
                }
            }

            if (injectableComponents == null)
            {
                return;
            }

            for (int i = 0; i < monoBehaviours.Count; i++)
            {
                var monoBehaviour = monoBehaviours[i];

                // Can be null for broken component references
                if (monoBehaviour != null
                    && IsInjectableMonoBehaviourType(monoBehaviour.GetType()))
                {
                    injectableComponents.Add(monoBehaviour);
                }
            }
        }

        public static bool IsInjectableMonoBehaviourType(Type type)
        {
            // Do not inject on installers since these are always injected before they are installed
            return type != null && !type.DerivesFrom<MonoInstaller>() && TypeAnalyzer.HasInfo(type);
        }

        public static IEnumerable<GameObject> GetRootGameObjects(Scene scene)
        {
#if ZEN_INTERNAL_PROFILING
            using (ProfileTimers.CreateTimedBlock("Searching Hierarchy"))
#endif
            {
                if (scene.isLoaded)
                {
                    return scene.GetRootGameObjects()
                        .Where(x => x.GetComponent<ProjectContext>() == null);
                }

                // Note: We can't use scene.GetRootObjects() here because that apparently fails with an exception
                // about the scene not being loaded yet when executed in Awake
                // We also can't use GameObject.FindObjectsOfType<Transform>() because that does not include inactive game objects
                // So we use Resources.FindObjectsOfTypeAll, even though that may include prefabs.  However, our assumption here
                // is that prefabs do not have their "scene" property set correctly so this should work
                //
                // It's important here that we only inject into root objects that are part of our scene, to properly support
                // multi-scene editing features of Unity 5.x
                //
                // Also, even with older Unity versions, if there is an object that is marked with DontDestroyOnLoad, then it will
                // be injected multiple times when another scene is loaded
                //
                // We also make sure not to inject into the project root objects which are injected by ProjectContext.
                return Resources.FindObjectsOfTypeAll<GameObject>()
                    .Where(x => x.transform.parent == null
                            && x.GetComponent<ProjectContext>() == null
                            && x.scene == scene);
            }
        }

#if UNITY_EDITOR
        // Returns a Transform in the DontDestroyOnLoad scene (or, if we're not in play mode, within the current active scene)
        // whose GameObject is inactive, and whose hide flags are set to HideAndDontSave. We can instantiate prefabs in here
        // without any of their Awake() methods firing.
        public static Transform GetOrCreateInactivePrefabParent()
        {
            if(_disabledIndestructibleGameObject == null ||
                (!Application.isPlaying && _disabledIndestructibleGameObject.scene != SceneManager.GetActiveScene()) ||
                !_disabledIndestructibleGameObject.scene.isLoaded)
            {
                var go = new GameObject("ZenUtilInternal_PrefabParent");
                go.hideFlags = HideFlags.HideAndDontSave;
                go.SetActive(false);

                if(Application.isPlaying)
                {
                    UnityEngine.Object.DontDestroyOnLoad(go);
                }

                _disabledIndestructibleGameObject = go;
            }

            return _disabledIndestructibleGameObject.transform;
        }
#endif

#endif
    }
}
