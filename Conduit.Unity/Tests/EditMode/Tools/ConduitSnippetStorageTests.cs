#nullable enable

using System;
using System.IO;
using System.Linq;
using Conduit;
using NUnit.Framework;
using UnityEditor;

public sealed class ConduitSnippetStorageTests
{
    bool hadPreference;
    bool originalPreference;

    [SetUp]
    public void SetUp()
    {
        hadPreference = EditorPrefs.HasKey(ConduitSnippetStorage.PreservePreferenceKey);
        originalPreference = ConduitSnippetStorage.PreserveSnippets;
        ConduitSnippetStorage.PreserveSnippets = false;
        EditorPrefs.DeleteKey(ConduitSnippetStorage.PreservePreferenceKey);
    }

    [TearDown]
    public void TearDown()
    {
        if (hadPreference)
            ConduitSnippetStorage.PreserveSnippets = originalPreference;
        else
        {
            ConduitSnippetStorage.PreserveSnippets = false;
            EditorPrefs.DeleteKey(ConduitSnippetStorage.PreservePreferenceKey);
        }
    }

    [Test]
    public void PreserveSnippets_DefaultsToFalseAndUsesEditorPrefs()
    {
        Assert.That(ConduitSnippetStorage.PreserveSnippets, Is.False);

        ConduitSnippetStorage.PreserveSnippets = true;

        Assert.That(
            EditorPrefs.GetBool(ConduitSnippetStorage.PreservePreferenceKey),
            Is.True
        );
    }

    [Test]
    public void EditorHandshakeIncludesPreservePreference()
    {
        ConduitSnippetStorage.PreserveSnippets = true;

        var handshake = ConduitConnection.CreateHandshake(
            ConduitProjectIdentity.GetProjectPath()
        );

        Assert.That(handshake.PreserveSnippets, Is.True);
    }

    [Test]
    public void OnlyExpiredSnippetsAreDeleted()
    {
        var directory = Path.Combine("Temp", nameof(OnlyExpiredSnippetsAreDeleted));
        Directory.CreateDirectory(directory);
        try
        {
            var now = DateTime.UtcNow;
            foreach (var (name, age) in new[] { ("1.cs", 9), ("1.dll", 9), ("2.cs", 1), ("3.json", 9), ("open-scenes.json", 9) })
            {
                var path = Path.Combine(directory, name);
                File.WriteAllText(path, "");
                File.SetLastWriteTimeUtc(path, now.AddDays(-age));
            }

            ConduitSnippetStorage.DeleteOlderThan(now.AddDays(-7), directory);

            Assert.That(Directory.GetFiles(directory).Select(Path.GetFileName), Is.EquivalentTo(new[] { "2.cs", "3.json", "open-scenes.json" }));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
