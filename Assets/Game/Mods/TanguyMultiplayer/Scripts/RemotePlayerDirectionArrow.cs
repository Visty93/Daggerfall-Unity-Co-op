using System.Collections.Generic;
using Mirror;
using UnityEngine;
using UnityEngine.Rendering;

// Viewer-local decoration. No collider, light, network identity or player movement.
// Run after the remote proxy's terrain-frame and visual-grounding LateUpdates.
[DefaultExecutionOrder(2200)]
[DisallowMultipleComponent]
public sealed class RemotePlayerDirectionArrow : MonoBehaviour
{
    public enum ArrowPlacement
    {
        Off = 0,
        Above = 1,
        Under = 2,
    }

    const string PreferenceKey = "DFUCoop.RemoteDirectionArrow";
    static bool preferenceLoaded;
    static ArrowPlacement preference;

    public static ArrowPlacement Placement
    {
        get
        {
            if (!preferenceLoaded)
            {
                preference = (ArrowPlacement)Mathf.Clamp(PlayerPrefs.GetInt(PreferenceKey, 0), 0, 2);
                preferenceLoaded = true;
            }
            return preference;
        }
        set
        {
            value = (ArrowPlacement)Mathf.Clamp((int)value, 0, 2);
            if (Placement == value) return;
            preference = value;
            PlayerPrefs.SetInt(PreferenceKey, (int)value);
            PlayerPrefs.Save();
        }
    }

    PlayerAssets owner;
    PositionMultiplayer position;
    GameObject arrow;
    Mesh mesh;
    Material material;
    bool creationFailed;

    void Awake()
    {
        owner = GetComponent<PlayerAssets>();
        position = GetComponent<PositionMultiplayer>();
    }

    void LateUpdate()
    {
        ArrowPlacement placement = Placement;
        bool visible = NetworkClient.active && owner != null && owner.isActiveAndEnabled &&
            owner.isClient && !owner.isLocalPlayer && owner.spriteMultiplayer != null &&
            owner.spriteMultiplayer.isActiveAndEnabled &&
            !owner.spriteMultiplayer.IsDownedVisualActive &&
            placement != ArrowPlacement.Off && Camera.main != null;

        // Reuse the same distance/world visibility as the character. The marker
        // must not reveal a player whose actual presentation has been culled.
        if (visible && position != null)
            visible = position.ShouldShowRemoteVisualForCurrentCoordinates() &&
                (position.visual == null || position.visual.activeInHierarchy);
        if (!visible)
        {
            SetVisible(false);
            return;
        }
        if (arrow == null && !CreateArrow()) return;

        // Use the synchronized player's yaw, never the billboard rotation or
        // movement direction. Backpedalling and strafing keep their real heading.
        Vector3 forward = transform.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.001f)
        {
            SetVisible(false);
            return;
        }

        Vector3 anchor = owner.GetRemoteVisualFootPosition();
        anchor.y = placement == ArrowPlacement.Above
            ? owner.GetRemoteVisualTopY() + 0.25f : anchor.y + 0.07f;
        arrow.transform.position = anchor;
        arrow.transform.rotation = Quaternion.LookRotation(forward.normalized, Vector3.up);
        SetVisible(true);
    }

    bool CreateArrow()
    {
        if (creationFailed) return false;
        // The same built-in sprite shader already used by the paperdoll path.
        // It supports vertex colours, stays readable in darkness, and depth-tests
        // normally against walls/floors. Never render this through geometry.
        Shader shader = Shader.Find("Sprites/Default");
        if (shader == null)
        {
            creationFailed = true;
            Debug.LogWarning("[DirectionArrowMP] Sprites/Default shader was unavailable.");
            return false;
        }

        material = new Material(shader);
        material.name = "MP direction arrow (local)";
        material.hideFlags = HideFlags.DontSave;
        mesh = BuildArrowMesh();
        arrow = new GameObject("MP Direction Arrow (visual only)");
        arrow.SetActive(false);
        arrow.transform.SetParent(transform, false);
        arrow.AddComponent<MeshFilter>().sharedMesh = mesh;
        MeshRenderer renderer = arrow.AddComponent<MeshRenderer>();
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = ShadowCastingMode.Off;
        renderer.receiveShadows = false;
        renderer.lightProbeUsage = LightProbeUsage.Off;
        renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
        return true;
    }

    static Mesh BuildArrowMesh()
    {
        // A shallow solid arrow, +Z = facing. Thickness and differently coloured
        // head/tail surfaces make front/back clearer than an edge-on flat quad.
        Vector3[] outline = {
            new Vector3(0f, 0f, 0.34f),
            new Vector3(0.22f, 0f, 0.03f),
            new Vector3(0.075f, 0f, 0.03f),
            new Vector3(0.075f, 0f, -0.28f),
            new Vector3(-0.075f, 0f, -0.28f),
            new Vector3(-0.075f, 0f, 0.03f),
            new Vector3(-0.22f, 0f, 0.03f),
        };
        var vertices = new List<Vector3>();
        var colors = new List<Color32>();
        var triangles = new List<int>();
        Vector3 top = Vector3.up * 0.03f;
        Vector3 bottom = -top;
        Color32 head = new Color32(255, 214, 75, 255);
        Color32 tail = new Color32(205, 145, 45, 255);
        Color32 edge = new Color32(115, 75, 25, 255);

        AddTriangle(vertices, colors, triangles, outline[0] + top,
            outline[1] + top, outline[6] + top, head);
        AddTriangle(vertices, colors, triangles, outline[2] + top,
            outline[3] + top, outline[4] + top, tail);
        AddTriangle(vertices, colors, triangles, outline[2] + top,
            outline[4] + top, outline[5] + top, tail);
        AddTriangle(vertices, colors, triangles, outline[0] + bottom,
            outline[6] + bottom, outline[1] + bottom, head);
        AddTriangle(vertices, colors, triangles, outline[2] + bottom,
            outline[4] + bottom, outline[3] + bottom, tail);
        AddTriangle(vertices, colors, triangles, outline[2] + bottom,
            outline[5] + bottom, outline[4] + bottom, tail);
        for (int i = 0; i < outline.Length; i++)
        {
            int next = (i + 1) % outline.Length;
            Color32 side = i == 0 || i == 6 ? head : edge;
            AddTriangle(vertices, colors, triangles, outline[i] + top,
                outline[i] + bottom, outline[next] + bottom, side);
            AddTriangle(vertices, colors, triangles, outline[i] + top,
                outline[next] + bottom, outline[next] + top, side);
        }
        Mesh result = new Mesh();
        result.name = "MP direction arrow mesh";
        result.hideFlags = HideFlags.DontSave;
        result.SetVertices(vertices);
        result.SetColors(colors);
        result.SetTriangles(triangles, 0);
        result.RecalculateNormals();
        result.RecalculateBounds();
        return result;
    }

    static void AddTriangle(List<Vector3> vertices, List<Color32> colors, List<int> triangles,
        Vector3 a, Vector3 b, Vector3 c, Color32 color)
    {
        int first = vertices.Count;
        vertices.Add(a);
        vertices.Add(b);
        vertices.Add(c);
        colors.Add(color);
        colors.Add(color);
        colors.Add(color);
        triangles.Add(first);
        triangles.Add(first + 1);
        triangles.Add(first + 2);
    }

    void SetVisible(bool visible)
    {
        if (arrow != null && arrow.activeSelf != visible)
            arrow.SetActive(visible);
    }

    void OnDisable()
    {
        SetVisible(false);
    }

    void OnDestroy()
    {
        if (arrow != null) Destroy(arrow);
        if (mesh != null) Destroy(mesh);
        if (material != null) Destroy(material);
    }
}
