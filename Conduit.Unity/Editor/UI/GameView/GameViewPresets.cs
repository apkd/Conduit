#nullable enable

using System;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Conduit
{
    // Unity stores a Game View's selection as an index per build-target group.
    sealed class GameViewPresets
    {
        const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly Type sizesType = EditorType("GameViewSizes");
        static readonly Type groupType = EditorType("GameViewSizeGroup");
        static readonly Type sizeType = EditorType("GameViewSize");
        static readonly Type kindType = EditorType("GameViewSizeType");
        static readonly object fixedResolution = Enum.Parse(kindType, "FixedResolution");
        static readonly PropertyInfo instance = sizesType.GetProperty("instance",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy)!;
        static readonly PropertyInfo currentGroup = sizesType.GetProperty("currentGroupType", Members)!;
        static readonly MethodInfo getGroup = sizesType.GetMethod("GetGroup", Members)!;
        static readonly MethodInfo getCount = groupType.GetMethod("GetTotalCount", Members)!;
        static readonly MethodInfo getCustomCount = groupType.GetMethod("GetCustomCount", Members)!;
        static readonly MethodInfo getSize = groupType.GetMethod("GetGameViewSize", Members)!;
        static readonly MethodInfo isRemoteSize = sizesType.GetMethod("IsRemoteScreenSize", Members)!;
        static readonly MethodInfo addSize = groupType.GetMethod("AddCustomSize", Members)!;
        static readonly MethodInfo removeSize = groupType.GetMethod("RemoveCustomSize", Members)!;
        static readonly MethodInfo save = sizesType.GetMethod("SaveToHDD", Members)!;
        static readonly ConstructorInfo constructor = sizeType.GetConstructor(
            Members, null, new[] { kindType, typeof(int), typeof(int), typeof(string) }, null)!;
        static readonly PropertyInfo kind = sizeType.GetProperty("sizeType", Members)!;
        static readonly PropertyInfo label = sizeType.GetProperty("baseText", Members)!;
        static readonly PropertyInfo width = sizeType.GetProperty("width", Members)!;
        static readonly PropertyInfo height = sizeType.GetProperty("height", Members)!;
        static readonly Type viewType = EditorType("GameView");
        static readonly PropertyInfo selectedIndex = viewType.GetProperty("selectedSizeIndex", Members)!;
        static readonly MethodInfo select = viewType.GetMethod("SizeSelectionCallback", Members)!;
        static readonly FieldInfo selectedIndices = viewType.GetField("m_SelectedSizes", Members)!;

        static Type EditorType(string name) => typeof(EditorWindow).Assembly.GetType("UnityEditor." + name, true)!;
        static object Sizes => instance.GetValue(null);
        internal static GameViewSizeGroupType CurrentGroup => (GameViewSizeGroupType)currentGroup.GetValue(Sizes);
        internal static int SelectedIndex(EditorWindow view) => (int)selectedIndex.GetValue(view);
        internal static int[] SelectedIndices(EditorWindow view) => (int[])selectedIndices.GetValue(view);
        internal static void Select(EditorWindow view, int index)
        {
            // The toolbar callback also refreshes the render target when this tab is covered.
            select.Invoke(view, new object?[] { index, null });
            view.Repaint();
        }

        readonly object group;
        readonly GameViewSizeGroupType type;
        internal int Count => (int)getCount.Invoke(group, null);

        internal GameViewPresets(GameViewSizeGroupType type)
        {
            this.type = type;
            group = getGroup.Invoke(Sizes, new object[] { type });
        }

        [Serializable]
        internal struct Preset
        {
            public bool isFixed;
            public bool isRemote;
            public string name;
            public Vector2Int size;

            internal bool HasFixedSize(Vector2Int resolution) => !isRemote && isFixed && size == resolution;

            // Unity changes the Remote/XR preset's label, kind and dimensions with the device.
            internal bool Matches(Preset other) => isRemote || other.isRemote
                ? isRemote && other.isRemote
                : isFixed == other.isFixed && name == other.name && size == other.size;
        }

        internal Preset Read(int index)
        {
            var value = getSize.Invoke(group, new object[] { index });
            return new Preset
            {
                isFixed = Equals(kind.GetValue(value), fixedResolution),
                isRemote = (bool)isRemoteSize.Invoke(Sizes, new object[] { type, index }),
                name = (string)label.GetValue(value),
                size = new Vector2Int((int)width.GetValue(value), (int)height.GetValue(value)),
            };
        }

        internal int Find(Preset preset, int hint = -1)
        {
            int count = Count;
            if (hint >= 0 && hint < count && Read(hint).Matches(preset))
                return hint;

            for (int i = 0; i < count; ++i)
                if (Read(i).Matches(preset))
                    return i;
            return -1;
        }

        internal int GetOrAddFixed(Preset preset)
        {
            int index = Find(preset);
            WithCurrentPresetFile(sizes =>
            {
                if (index >= 0)
                    return;
                index = Count;
                var size = constructor.Invoke(new[] { fixedResolution, preset.size.x, preset.size.y, preset.name });
                addSize.Invoke(group, new[] { size });
                save.Invoke(sizes, null);
            });
            return index;
        }

        internal void RemoveCustom(int index) =>
            WithCurrentPresetFile(sizes =>
            {
                removeSize.Invoke(group, new object[] { index });
                save.Invoke(sizes, null);
            });

        static void WithCurrentPresetFile(Action<UnityEngine.Object> use)
        {
            // Layouts store indices into a user-wide file. A stale copy can select the wrong preset
            // after restart, and saving it would overwrite every group's newer presets.
            string directory = InternalEditorUtility.unityPreferencesFolder;
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "GameViewSizes.asset");
            using var gate = new FileStream(path + ".conduit-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            gate.Lock(0, 1);
            var sizes = (UnityEngine.Object)Sizes;
            if (File.Exists(path))
            {
                string snapshot = Path.Combine(Path.GetTempPath(), $"conduit-presets-{Guid.NewGuid():N}.asset");
                try
                {
                    InternalEditorUtility.SaveToSerializedFileAndForget(new[] { sizes }, snapshot, true);
                    if (!File.ReadAllBytes(snapshot).AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                        throw new InvalidOperationException(
                            "Game View presets on disk differ from this editor's copy. Reopen the project before changing presets.");
                }
                finally
                {
                    File.Delete(snapshot);
                }
            }
            else
                foreach (GameViewSizeGroupType type in Enum.GetValues(typeof(GameViewSizeGroupType)))
                    if ((int)getCustomCount.Invoke(getGroup.Invoke(sizes, new object[] { type }), null) > 0)
                        throw new InvalidOperationException("The saved Game View preset file is missing. Reopen the project to reload its presets.");

            use(sizes);
        }
    }
}
