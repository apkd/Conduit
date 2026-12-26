#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Conduit
{
    // Unity stores a Game View's selection as an index per build-target group.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class GameViewPresets
    {
        const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly Type sizesType = EditorType("GameViewSizes");
        static readonly Type groupType = EditorType("GameViewSizeGroup");
        static readonly Type sizeType = EditorType("GameViewSize");
        static readonly Type viewType = EditorType("GameView");
        static readonly PropertyInfo instance = sizesType.GetProperty("instance",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy)!;
        static readonly PropertyInfo currentGroup = sizesType.GetProperty("currentGroupType", Members)!;
        static readonly MethodInfo getGroup = sizesType.GetMethod("GetGroup", Members)!;
        static readonly MethodInfo isRemote = sizesType.GetMethod("IsRemoteScreenSize", Members)!;
        static readonly MethodInfo save = sizesType.GetMethod("SaveToHDD", Members)!;
        static readonly MethodInfo getSize = groupType.GetMethod("GetGameViewSize", Members)!;
        static readonly MethodInfo isCustom = groupType.GetMethod("IsCustomSize", Members)!;
        static readonly MethodInfo getNames = groupType.GetMethod("GetDisplayTexts", Members)!;
        static readonly MethodInfo remove = groupType.GetMethod("RemoveCustomSize", Members)!;
        static readonly MethodInfo setSize = sizeType.GetMethod("Set", Members)!;
        static readonly PropertyInfo selectedIndex = viewType.GetProperty("selectedSizeIndex", Members)!;
        static readonly FieldInfo selectedIndices = viewType.GetField("m_SelectedSizes", Members)!;
        static readonly MethodInfo updateZoom = viewType.GetMethod("UpdateZoomAreaAndParent", Members)!;
        static readonly MethodInfo updateRenderTarget = viewType.GetMethod("OnResized", Members)!;

        static Type EditorType(string name) => typeof(EditorWindow).Assembly.GetType("UnityEditor." + name, true)!;
        static object Sizes => instance.GetValue(null)!;
        static object Size(GameViewSizeGroupType group, int index) => getSize.Invoke(Group(group), new object[] { index })!;

        internal static string FilePath => Path.Combine(InternalEditorUtility.unityPreferencesFolder, "GameViewSizes.asset");
        internal static object Group(GameViewSizeGroupType group) => getGroup.Invoke(Sizes, new object[] { group })!;
        internal static GameViewSizeGroupType CurrentGroup => (GameViewSizeGroupType)currentGroup.GetValue(Sizes)!;
        internal static EditorWindow[] Views => Array.ConvertAll(Resources.FindObjectsOfTypeAll(viewType), view => (EditorWindow)view);
        internal static int SelectedIndex(EditorWindow view) => (int)selectedIndex.GetValue(view)!;
        internal static int[] SelectedIndices(EditorWindow view) => (int[])selectedIndices.GetValue(view)!;
        internal static Preset Read(GameViewSizeGroupType group, int index) => Preset.From(Size(group, index));
        internal static string[] Names(GameViewSizeGroupType group) => (string[])getNames.Invoke(Group(group), null)!;
        internal static void Remove(GameViewSizeGroupType group, int index) => remove.Invoke(Group(group), new object[] { index });
        internal static void Save() => save.Invoke(Sizes, null);

        /// <summary>Finds a preset by its value, preferably at its last known index.</summary>
        internal static int? Find(GameViewSizeGroupType group, int index, Preset preset)
        {
            var matches = Enumerable.Range(0, Names(group).Length)
                .Where(candidate => Read(group, candidate).Equals(preset))
                .ToArray();
            return matches.Contains(index) ? index
                : matches.Length == 1 ? matches[0]
                : (int?)null;
        }

        internal static bool IsCustom(GameViewSizeGroupType group, int index)
            => (bool)isCustom.Invoke(Group(group), new object[] { index })!;

        internal static bool IsRemote(GameViewSizeGroupType group, int index)
            => (bool)isRemote.Invoke(Sizes, new object[] { group, index })!;

        /// <summary>The serialized fields of Unity's internal <c>GameViewSize</c>.</summary>
        [Serializable]
        internal struct Preset
        {
            const int FixedResolution = 1;

            public string m_BaseText;
            public int m_SizeType;
            public int m_Width;
            public int m_Height;

            internal static Preset From(object size) => JsonUtility.FromJson<Preset>(JsonUtility.ToJson(size));
            internal object ToSize() => JsonUtility.FromJson(JsonUtility.ToJson(this), sizeType);

            internal Preset Resize(Vector2Int resolution) => new()
            {
                m_BaseText = m_BaseText,
                m_SizeType = FixedResolution,
                m_Width = resolution.x,
                m_Height = resolution.y,
            };
        }

        /// <summary>Changes a preset in memory if it still equals <paramref name="from"/>.</summary>
        internal static void Replace(GameViewSizeGroupType group, int index, Preset from, Preset to)
        {
            var size = Size(group, index);
            if (!Preset.From(size).Equals(from))
                return;

            setSize.Invoke(size, new[] { to.ToSize() });
            RefreshViews();
        }

        internal static void RefreshViews()
        {
            foreach (var view in Views)
            {
                // a view behind another tab does not repaint, so its render target needs an explicit update
                updateZoom.Invoke(view, null);
                updateRenderTarget.Invoke(view, null);
                view.Repaint();
            }
        }

        /// <summary>Whether Unity's preset file contains exactly the presets that are in memory.</summary>
        internal static bool MatchesFile()
        {
            if (!File.Exists(FilePath))
                return false;

            string snapshot = Path.Combine(Path.GetTempPath(), $"conduit-presets-{Guid.NewGuid():N}.asset");
            try
            {
                InternalEditorUtility.SaveToSerializedFileAndForget(new[] { (UnityEngine.Object)Sizes }, snapshot, true);
                return File.ReadAllBytes(snapshot).AsSpan().SequenceEqual(File.ReadAllBytes(FilePath));
            }
            finally
            {
                File.Delete(snapshot);
            }
        }
    }
}
