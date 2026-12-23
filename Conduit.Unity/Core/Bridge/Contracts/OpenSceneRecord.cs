#nullable enable

using System;
using System.IO;

namespace Conduit
{
    /// <summary>The user's open scenes. Unity's own record goes stale after test runs, and a killed Editor cannot correct it.</summary>
    [Serializable]
    sealed class OpenSceneRecord
    {
        public OpenScene[] scenes = Array.Empty<OpenScene>();

        public OpenScene[] Scenes { get => scenes; set => scenes = value; }

        internal static string GetPath(string projectPath) => Path.Combine(projectPath, "Library", "Conduit", "open-scenes.json");
    }

    [Serializable]
    sealed class OpenScene
    {
        public string path = string.Empty;
        public bool is_loaded;
        public bool is_active;
        public bool is_sub_scene;
        public bool is_dirty;

        public string Path { get => path; set => path = value; }
        public bool IsLoaded { get => is_loaded; set => is_loaded = value; }
        public bool IsActive { get => is_active; set => is_active = value; }
        public bool IsSubScene { get => is_sub_scene; set => is_sub_scene = value; }
        /// <summary>True if the scene had unsaved changes. In Play Mode this describes the moment before entering.</summary>
        public bool IsDirty { get => is_dirty; set => is_dirty = value; }
    }
}
