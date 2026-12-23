#nullable enable

using System;
using UnityEngine;

sealed class ProjectSettingsArrayFixture : ScriptableObject
{
    [SerializeField] internal string[] layers = { "Collectibles", "NPCs" };

    [SerializeField]
    int[] values = { 1 };

    [SerializeField]
    internal Color tint = new(0.25f, 0.5f, 0.75f, 1f);

    [SerializeField]
    internal UnityEngine.Object?[] references = Array.Empty<UnityEngine.Object?>();

    [SerializeField]
    internal Bounds[] areas = Array.Empty<Bounds>();
}
