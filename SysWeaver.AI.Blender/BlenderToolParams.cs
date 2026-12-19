using System;

namespace SysWeaver.AI
{

    /// <summary>
    /// Parameters for creating an object in the Blender scene.
    /// </summary>
    public sealed class BlenderCreateObjectParams
    {
        /// <summary>
        /// The type of object to create, one of:
        /// CUBE, UV_SPHERE, ICO_SPHERE, CYLINDER, CONE, TORUS, PLANE, CIRCLE, GRID, MONKEY, TEXT, EMPTY, CAMERA, POINT_LIGHT, SUN_LIGHT, SPOT_LIGHT, AREA_LIGHT.
        /// </summary>
        public String Type = "CUBE";

        /// <summary>
        /// The name of the new object, Blender adds a suffix (ex: ".001") if the name is already used.
        /// </summary>
        [AiOptional]
        public String Name;

        /// <summary>
        /// The location [x, y, z] in meters (Z is up).
        /// </summary>
        [AiOptional]
        public float[] Location;

        /// <summary>
        /// The rotation [x, y, z] in degrees (XYZ euler).
        /// </summary>
        [AiOptional]
        public float[] Rotation;

        /// <summary>
        /// The scale [x, y, z], the default size of most primitives is 2 meters.
        /// </summary>
        [AiOptional]
        public float[] Scale;

        /// <summary>
        /// Rotate the object so that it points at this location [x, y, z] (used for cameras and lights).
        /// </summary>
        [AiOptional]
        public float[] LookAt;

        /// <summary>
        /// The color [r, g, b] or [r, g, b, a] (0 to 1): the base color of a new material for meshes and text, the light color for lights.
        /// </summary>
        [AiOptional]
        public float[] Color;

        /// <summary>
        /// The power of a light in watts (sun lights use W/m², ex: 3).
        /// </summary>
        public float? Energy;

        /// <summary>
        /// The text of a TEXT object.
        /// </summary>
        [AiOptional]
        public String Text;

        /// <summary>
        /// For a CAMERA: make it the active camera (used for rendering), the default is true.
        /// </summary>
        public bool? MakeActiveCamera;
    }


    /// <summary>
    /// Parameters for changing an object in the Blender scene, only the supplied values are changed.
    /// </summary>
    public sealed class BlenderModifyObjectParams
    {
        /// <summary>
        /// The name of the object to change.
        /// </summary>
        public String Name;

        /// <summary>
        /// A new name for the object.
        /// </summary>
        [AiOptional]
        public String NewName;

        /// <summary>
        /// The new location [x, y, z] in meters (Z is up).
        /// </summary>
        [AiOptional]
        public float[] Location;

        /// <summary>
        /// The new rotation [x, y, z] in degrees (XYZ euler).
        /// </summary>
        [AiOptional]
        public float[] Rotation;

        /// <summary>
        /// The new scale [x, y, z].
        /// </summary>
        [AiOptional]
        public float[] Scale;

        /// <summary>
        /// Rotate the object so that it points at this location [x, y, z] (used for cameras and lights).
        /// </summary>
        [AiOptional]
        public float[] LookAt;

        /// <summary>
        /// Show or hide the object (in renders and the viewport).
        /// </summary>
        public bool? Visible;

        /// <summary>
        /// The name of the new parent object, an empty string removes the parent.
        /// </summary>
        [AiOptional]
        public String Parent;
    }


    /// <summary>
    /// Parameters for deleting objects from the Blender scene.
    /// </summary>
    public sealed class BlenderDeleteObjectsParams
    {
        /// <summary>
        /// The names of the objects to delete.
        /// </summary>
        public String[] Names;
    }


    /// <summary>
    /// Parameters for creating or changing the material of an object (a Principled BSDF material), only the supplied values are changed.
    /// </summary>
    public sealed class BlenderMaterialParams
    {
        /// <summary>
        /// The name of the object.
        /// </summary>
        public String Name;

        /// <summary>
        /// The name of the material to use, an existing material is shared, else a new one is created.
        /// If not supplied, the active material of the object is changed (one is created if it has none).
        /// </summary>
        [AiOptional]
        public String Material;

        /// <summary>
        /// The base color [r, g, b] or [r, g, b, a] (0 to 1, linear).
        /// </summary>
        [AiOptional]
        public float[] Color;

        /// <summary>
        /// Metallic (0 to 1).
        /// </summary>
        public float? Metallic;

        /// <summary>
        /// Roughness (0 = mirror like, 1 = diffuse).
        /// </summary>
        public float? Roughness;

        /// <summary>
        /// The emission color [r, g, b] (0 to 1).
        /// </summary>
        [AiOptional]
        public float[] EmissionColor;

        /// <summary>
        /// The emission strength (0 = no emission).
        /// </summary>
        public float? EmissionStrength;

        /// <summary>
        /// The alpha (opacity, 0 to 1).
        /// </summary>
        public float? Alpha;

        /// <summary>
        /// The transmission (0 to 1, 1 = glass like).
        /// </summary>
        public float? Transmission;
    }


    /// <summary>
    /// Parameters for rendering an image of the Blender scene.
    /// </summary>
    public sealed class BlenderRenderParams
    {
        /// <summary>
        /// The width in pixels, the default is the width of the scene (1920 for a new scene).
        /// </summary>
        public int? Width;

        /// <summary>
        /// The height in pixels, the default is the height of the scene (1080 for a new scene).
        /// </summary>
        public int? Height;

        /// <summary>
        /// The render engine: EEVEE (fast, the default for a new scene), CYCLES (path traced, slow but realistic) or WORKBENCH (flat preview, fastest).
        /// The default is the engine of the scene.
        /// </summary>
        [AiOptional]
        public String Engine;

        /// <summary>
        /// The number of samples (higher = less noise and slower), the default is the setting of the scene.
        /// </summary>
        public int? Samples;

        /// <summary>
        /// The name of the camera to render from (it becomes the active camera), the default is the active camera.
        /// A camera that frames all objects is created if the scene has no camera.
        /// </summary>
        [AiOptional]
        public String Camera;

        /// <summary>
        /// If true, the camera is moved so that it frames all objects before rendering.
        /// </summary>
        public bool? FrameCamera;

        /// <summary>
        /// The frame (of an animation) to render, the default is the current frame.
        /// </summary>
        public int? Frame;

        /// <summary>
        /// The image format: PNG (the default) or JPEG.
        /// </summary>
        [AiOptional]
        public String Format;

        /// <summary>
        /// If true, the background is transparent (PNG only).
        /// </summary>
        public bool? Transparent;

        /// <summary>
        /// The file name (without extension) of the image.
        /// </summary>
        [AiOptional]
        public String Filename;
    }


    /// <summary>
    /// Parameters for exporting the Blender scene to a file.
    /// </summary>
    public sealed class BlenderExportParams
    {
        /// <summary>
        /// The file format: GLB (the default), GLTF, FBX, OBJ, STL, PLY, USD, USDZ or BLEND (a copy of the Blender scene file).
        /// </summary>
        [AiOptional]
        public String Format;

        /// <summary>
        /// The names of the objects to export, all objects are exported if not supplied (ignored for BLEND).
        /// </summary>
        [AiOptional]
        public String[] Objects;

        /// <summary>
        /// The file name (without extension).
        /// </summary>
        [AiOptional]
        public String Filename;
    }


    /// <summary>
    /// Python code to execute in Blender.
    /// </summary>
    public sealed class BlenderCodeParams
    {
        /// <summary>
        /// The Python code. The modules bpy, mathutils and math are imported.
        /// Text printed by the code is returned, so is the value of a variable named "result" (if it's JSON serializable, else its repr).
        /// Files written to the folder in the variable OUTPUT_DIR are returned as urls (ex: renders and exports).
        /// The scene is saved after the code has run.
        /// </summary>
        public String Code;
    }


    /// <summary>
    /// Parameters for starting a new scene.
    /// </summary>
    public sealed class BlenderNewSceneParams
    {
        /// <summary>
        /// If true, the new scene is empty, else it's the Blender default scene (a cube, a camera and a light).
        /// </summary>
        public bool? Empty;
    }

}
