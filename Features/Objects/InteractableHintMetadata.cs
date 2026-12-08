using AdminToys;
using UnityEngine;

namespace ProjectMER.Features.Objects;

/// <summary>Server-side display name for an interactable toy.</summary>
public sealed class InteractableHintMetadata : MonoBehaviour
{
    public string DisplayName { get; private set; } = string.Empty;

    public static void SetDisplayName(InvisibleInteractableToy toy, string? displayName)
    {
        string value = string.IsNullOrWhiteSpace(displayName) ? string.Empty : displayName!;
        if (toy.TryGetComponent(out InteractableHintMetadata metadata))
            metadata.DisplayName = value;
        else if (value.Length != 0)
            toy.gameObject.AddComponent<InteractableHintMetadata>().DisplayName = value;
    }
}
