#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{

    sealed class ProjectSetting
    {
        internal ProjectSetting(
            string key,
            Func<string> read,
            Func<string, string?>? set,
            Func<string, string?>? add,
            Action? remove,
            bool clearsOnRemove)
        {
            Key = key;
            CompactKey = ProjectSettingKey.Compact(key);
            Tokens = ProjectSettingKey.Tokens(key);
            Read = read;
            SetValue = set;
            AddValue = add;
            ClearsOnRemove = clearsOnRemove;
            RemoveElement = clearsOnRemove ? () => set!(string.Empty) : remove;
        }

        internal string Key { get; }
        internal string CompactKey { get; }
        internal string[] Tokens { get; }
        internal Func<string> Read { get; }
        /// <summary>Writes a value and returns it in the format of <see cref="Read"/>, or null if that is unknown.</summary>
        internal Func<string, string?>? SetValue { get; }
        /// <inheritdoc cref="SetValue"/>
        internal Func<string, string?>? AddValue { get; }
        internal Action? RemoveElement { get; }
        internal bool ClearsOnRemove { get; }
        internal ProjectSettingOperations Operations
            => (SetValue == null ? ProjectSettingOperations.None : ProjectSettingOperations.Set)
               | (AddValue == null ? ProjectSettingOperations.None : ProjectSettingOperations.AddElement)
               | (RemoveElement == null ? ProjectSettingOperations.None : ProjectSettingOperations.RemoveElement);
    }

    [Flags]
    enum ProjectSettingOperations
    {
        None = 0,
        Set = 1 << 0,
        AddElement = 1 << 1,
        RemoveElement = 1 << 2,
    }
}
