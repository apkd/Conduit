#nullable enable

using System;
using UnityEngine;

sealed class ProjectSettingsArrayFixture : ScriptableObject
{
    [SerializeField] internal string[] layers = { "Collectibles", "NPCs" };

    [SerializeField]
    int[] values = { 1 };

    [SerializeField]
    internal UnityEngine.Object?[] references = Array.Empty<UnityEngine.Object?>();

    [SerializeField]
    internal Bounds[] areas = Array.Empty<Bounds>();
}
