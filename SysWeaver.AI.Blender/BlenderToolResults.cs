using System;

namespace SysWeaver.AI
{

    /// <summary>
    /// Short information about an object in the Blender scene.
    /// </summary>
    public class BlenderObject
    {
        /// <summary>
        /// The name of the object.
        /// </summary>
        public String Name;

        /// <summary>
        /// The Blender object type, ex: MESH, CAMERA, LIGHT, EMPTY, FONT, CURVE.
        /// </summary>
        public String Type;

        /// <summary>
        /// The location [x, y, z] in meters.
        /// </summary>
        public float[] Location;

        /// <summary>
        /// The rotation [x, y, z] in degrees (XYZ euler).
        /// </summary>
        public float[] Rotation;

        /// <summary>
        /// The scale [x, y, z].
        /// </summary>
        public float[] Scale;

        /// <summary>
        /// The size [x, y, z] of the bounding box in meters (scaled).
        /// </summary>
        public float[] Dimensions;

        /// <summary>
        /// True if the object is rendered.
        /// </summary>
        public bool Visible;

        /// <summary>
        /// The name of the parent object, null if none.
        /// </summary>
        public String Parent;

        /// <summary>
        /// The names of the materials of the object.
        /// </summary>
        public String[] Materials;
    }


    /// <summary>
    /// Detailed information about an object in the Blender scene.
    /// </summary>
    public sealed class BlenderObjectInfo : BlenderObject
    {
        /// <summary>
        /// The rotation mode, ex: XYZ or QUATERNION.
        /// </summary>
        public String RotationMode;

        /// <summary>
        /// The names of the child objects.
        /// </summary>
        public String[] Children;

        /// <summary>
        /// The modifiers of the object.
        /// </summary>
        public BlenderModifier[] Modifiers;

        /// <summary>
        /// The minimum corner [x, y, z] of the world space bounding box, null for objects without geometry.
        /// </summary>
        public float[] WorldBoundsMin;

        /// <summary>
        /// The maximum corner [x, y, z] of the world space bounding box, null for objects without geometry.
        /// </summary>
        public float[] WorldBoundsMax;

        /// <summary>
        /// Mesh statistics (for MESH objects).
        /// </summary>
        public BlenderMeshInfo Mesh;

        /// <summary>
        /// Light settings (for LIGHT objects).
        /// </summary>
        public BlenderLightInfo Light;

        /// <summary>
        /// Camera settings (for CAMERA objects).
        /// </summary>
        public BlenderCameraInfo Camera;

        /// <summary>
        /// The text (for FONT objects).
        /// </summary>
        public String Text;

        /// <summary>
        /// The custom properties of the object as a JSON object, null if none.
        /// </summary>
        public String CustomProperties;
    }


    /// <summary>
    /// A modifier of an object.
    /// </summary>
    public sealed class BlenderModifier
    {
        /// <summary>
        /// The name of the modifier.
        /// </summary>
        public String Name;

        /// <summary>
        /// The type of the modifier, ex: SUBSURF, BEVEL, ARRAY.
        /// </summary>
        public String Type;
    }


    /// <summary>
    /// Mesh statistics.
    /// </summary>
    public sealed class BlenderMeshInfo
    {
        /// <summary>
        /// The number of vertices.
        /// </summary>
        public int Vertices;

        /// <summary>
        /// The number of edges.
        /// </summary>
        public int Edges;

        /// <summary>
        /// The number of faces.
        /// </summary>
        public int Faces;

        /// <summary>
        /// The names of the UV layers.
        /// </summary>
        public String[] UvLayers;
    }


    /// <summary>
    /// Light settings.
    /// </summary>
    public sealed class BlenderLightInfo
    {
        /// <summary>
        /// The light type: POINT, SUN, SPOT or AREA.
        /// </summary>
        public String Type;

        /// <summary>
        /// The power in watts (W/m² for sun lights).
        /// </summary>
        public float Energy;

        /// <summary>
        /// The color [r, g, b].
        /// </summary>
        public float[] Color;
    }


    /// <summary>
    /// Camera settings.
    /// </summary>
    public sealed class BlenderCameraInfo
    {
        /// <summary>
        /// The camera type: PERSP, ORTHO or PANO.
        /// </summary>
        public String Type;

        /// <summary>
        /// The focal length in millimeters.
        /// </summary>
        public float Lens;

        /// <summary>
        /// The near clip distance.
        /// </summary>
        public float ClipStart;

        /// <summary>
        /// The far clip distance.
        /// </summary>
        public float ClipEnd;
    }


    /// <summary>
    /// Information about the Blender scene.
    /// </summary>
    public sealed class BlenderSceneInfo
    {
        /// <summary>
        /// The Blender version.
        /// </summary>
        public String BlenderVersion;

        /// <summary>
        /// The name of the scene.
        /// </summary>
        public String Name;

        /// <summary>
        /// The number of objects in the scene.
        /// </summary>
        public int ObjectCount;

        /// <summary>
        /// The objects (at most 200).
        /// </summary>
        public BlenderObject[] Objects;

        /// <summary>
        /// The names of the materials (at most 200).
        /// </summary>
        public String[] Materials;

        /// <summary>
        /// The name of the active camera, null if none.
        /// </summary>
        public String Camera;

        /// <summary>
        /// The render engine, ex: BLENDER_EEVEE, CYCLES, BLENDER_WORKBENCH.
        /// </summary>
        public String RenderEngine;

        /// <summary>
        /// The render resolution [width, height, percentage].
        /// </summary>
        public int[] Resolution;

        /// <summary>
        /// The first frame of the animation.
        /// </summary>
        public int FrameStart;

        /// <summary>
        /// The last frame of the animation.
        /// </summary>
        public int FrameEnd;

        /// <summary>
        /// The current frame.
        /// </summary>
        public int FrameCurrent;

        /// <summary>
        /// Frames per second.
        /// </summary>
        public int Fps;

        /// <summary>
        /// The unit system, ex: METRIC.
        /// </summary>
        public String UnitSystem;
    }


    /// <summary>
    /// The result of deleting objects.
    /// </summary>
    public sealed class BlenderDeleteResult
    {
        /// <summary>
        /// The names of the deleted objects.
        /// </summary>
        public String[] Deleted;

        /// <summary>
        /// The names of objects that didn't exist.
        /// </summary>
        public String[] Missing;
    }


    /// <summary>
    /// The result of setting a material.
    /// </summary>
    public sealed class BlenderMaterialResult
    {
        /// <summary>
        /// The name of the object.
        /// </summary>
        public String Object;

        /// <summary>
        /// The name of the material.
        /// </summary>
        public String Material;
    }


    /// <summary>
    /// The result of an operation that creates files.
    /// </summary>
    public class BlenderFilesResult
    {
        /// <summary>
        /// The urls of the created files.
        /// </summary>
        public String[] Files;
    }


    /// <summary>
    /// The result of a render.
    /// </summary>
    public sealed class BlenderRenderResult : BlenderFilesResult
    {
        /// <summary>
        /// The render engine used.
        /// </summary>
        public String Engine;

        /// <summary>
        /// The resolution [width, height] of the image.
        /// </summary>
        public int[] Resolution;

        /// <summary>
        /// The name of the camera used.
        /// </summary>
        public String Camera;

        /// <summary>
        /// Changes made to the scene to be able to render (ex: a camera or light was added).
        /// </summary>
        public String[] Notes;
    }


    /// <summary>
    /// The result of executing Python code.
    /// </summary>
    public sealed class BlenderCodeResult : BlenderFilesResult
    {
        /// <summary>
        /// True if the code ran without exceptions.
        /// </summary>
        public bool Success;

        /// <summary>
        /// The text printed by the code (the end of it if it's long).
        /// </summary>
        public String Output;

        /// <summary>
        /// The value of the "result" variable as JSON, null if not set.
        /// </summary>
        public String Result;

        /// <summary>
        /// The exception message if the code failed.
        /// </summary>
        public String Error;

        /// <summary>
        /// The Python traceback if the code failed.
        /// </summary>
        public String Trace;
    }


    /// <summary>
    /// The status of the Blender service.
    /// </summary>
    public sealed class BlenderStatus
    {
        /// <summary>
        /// The Blender executable.
        /// </summary>
        public String BlenderExe;

        /// <summary>
        /// The max number of operations that runs at the same time.
        /// </summary>
        public int MaxConcurrent;

        /// <summary>
        /// The number of Blender processes.
        /// </summary>
        public int Processes;

        /// <summary>
        /// The number of running operations.
        /// </summary>
        public int Running;

        /// <summary>
        /// The number of queued operations.
        /// </summary>
        public int Queued;

        /// <summary>
        /// The number of completed operations.
        /// </summary>
        public long Completed;

        /// <summary>
        /// The number of failed operations (errors in Blender, time outs etc).
        /// </summary>
        public long Failed;

        /// <summary>
        /// The number of Blender processes that have been started.
        /// </summary>
        public long ProcessesStarted;

        /// <summary>
        /// The number of files deleted by the pruning of old files.
        /// </summary>
        public long PrunedFiles;

        /// <summary>
        /// The disc folders where files are stored when there is no user storage.
        /// </summary>
        public String[] OutputFolders;

        /// <summary>
        /// True if the output folders are served by a file http server module.
        /// </summary>
        public bool OutputServed;

        /// <summary>
        /// True if files are stored in the user storage (when there is a logged in user).
        /// </summary>
        public bool HaveUserStorage;
    }

}
