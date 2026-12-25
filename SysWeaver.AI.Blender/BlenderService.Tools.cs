using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public sealed partial class BlenderService
    {

        /// <summary>
        /// Get information about the current Blender scene: its objects (name, type, location, rotation in degrees, scale, dimensions, materials),
        /// the active camera, the render engine and resolution and the frame range.
        /// Each chat has its own scene, a new scene is the Blender default scene (a cube, a camera and a light).
        /// Coordinates are in meters and Z is up.
        /// </summary>
        /// <param name="request">The request</param>
        /// <returns>Information about the scene</returns>
        [WebApi]
        [AiTool("🧊")]
        public async Task<BlenderSceneInfo> GetSceneInfo(HttpServerRequest request)
            => (await Run(request, "scene_info", null).ConfigureAwait(false)).GetOrThrow<BlenderSceneInfo>();


        /// <summary>
        /// Get detailed information about an object in the Blender scene: transform, world space bounding box, materials, modifiers,
        /// mesh statistics, light or camera settings and custom properties.
        /// </summary>
        /// <param name="name">The name of the object</param>
        /// <param name="request">The request</param>
        /// <returns>Information about the object</returns>
        [WebApi]
        [AiTool("🧊")]
        public async Task<BlenderObjectInfo> GetObjectInfo(String name, HttpServerRequest request)
        {
            var r = await Run(request, "object_info", new JsonObject { ["name"] = name }).ConfigureAwait(false);
            if (r.Ok && (r.Result is JsonObject o) && (o["customProperties"] is JsonObject cp))
                o["customProperties"] = cp.ToJsonString();
            return r.GetOrThrow<BlenderObjectInfo>();
        }


        /// <summary>
        /// Create an object in the Blender scene: a primitive mesh (cube, sphere, cylinder, cone, torus, plane, monkey etc), a text, an empty, a camera or a light.
        /// A new camera becomes the active camera (used when rendering) unless MakeActiveCamera is false.
        /// Use LookAt to aim cameras and lights at a point.
        /// </summary>
        /// <param name="p">The object to create</param>
        /// <param name="request">The request</param>
        /// <returns>The created object (Blender may change the name if it's already used)</returns>
        [WebApi]
        [AiTool("🧊➕")]
        public async Task<BlenderObject> CreateObject(BlenderCreateObjectParams p, HttpServerRequest request)
            => (await Run(request, "create_object", p).ConfigureAwait(false)).GetOrThrow<BlenderObject>();


        /// <summary>
        /// Change an object in the Blender scene: name, location, rotation, scale, look at a point, visibility or parent.
        /// Only the supplied values are changed.
        /// </summary>
        /// <param name="p">The changes</param>
        /// <param name="request">The request</param>
        /// <returns>The changed object</returns>
        [WebApi]
        [AiTool("🧊✏️")]
        public async Task<BlenderObject> ModifyObject(BlenderModifyObjectParams p, HttpServerRequest request)
            => (await Run(request, "modify_object", p).ConfigureAwait(false)).GetOrThrow<BlenderObject>();


        /// <summary>
        /// Delete objects from the Blender scene.
        /// </summary>
        /// <param name="p">The objects to delete</param>
        /// <param name="request">The request</param>
        /// <returns>The deleted objects and the names that didn't exist</returns>
        [WebApi]
        [AiTool("🧊🗑️")]
        public async Task<BlenderDeleteResult> DeleteObjects(BlenderDeleteObjectsParams p, HttpServerRequest request)
            => (await Run(request, "delete_objects", p).ConfigureAwait(false)).GetOrThrow<BlenderDeleteResult>();


        /// <summary>
        /// Create or change the material of an object in the Blender scene (a Principled BSDF material): color, metallic, roughness, emission, alpha and transmission.
        /// Only the supplied values are changed. Colors are linear RGB(A) values from 0 to 1.
        /// </summary>
        /// <param name="p">The material settings</param>
        /// <param name="request">The request</param>
        /// <returns>The object and material names</returns>
        [WebApi]
        [AiTool("🎨")]
        public async Task<BlenderMaterialResult> SetMaterial(BlenderMaterialParams p, HttpServerRequest request)
            => (await Run(request, "set_material", p).ConfigureAwait(false)).GetOrThrow<BlenderMaterialResult>();


        /// <summary>
        /// Render an image of the Blender scene from the active camera (or a named camera).
        /// If the scene has no camera, one that frames all objects is created; if it has no lights (and the world is dark) a sun is added.
        /// EEVEE renders in seconds, CYCLES can take minutes for large images or many samples (use few samples, ex: 32 to 64, for previews).
        /// Show the image to the user using its url (ex: as a markdown image).
        /// </summary>
        /// <param name="p">The render settings</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the image and the settings used</returns>
        [WebApi]
        [AiTool("📷")]
        public async Task<BlenderRenderResult> Render(BlenderRenderParams p, HttpServerRequest request)
        {
            var r = await Run(request, "render", p).ConfigureAwait(false);
            var res = r.GetOrThrow<BlenderRenderResult>();
            res.Files = r.Files;
            return res;
        }


        /// <summary>
        /// Export the Blender scene (or some of its objects) to a file: GLB / GLTF (web and game engines), FBX, OBJ, STL (3D printing), PLY, USD / USDZ or BLEND (the Blender file).
        /// Give the user the url of the file.
        /// </summary>
        /// <param name="p">The export settings</param>
        /// <param name="request">The request</param>
        /// <returns>The urls of the exported files</returns>
        [WebApi]
        [AiTool("📦")]
        public async Task<BlenderFilesResult> Export(BlenderExportParams p, HttpServerRequest request)
        {
            var r = await Run(request, "export", p).ConfigureAwait(false);
            if (!r.Ok)
                throw new Exception("Blender: " + r.Error);
            return new BlenderFilesResult
            {
                Files = r.Files,
            };
        }


        /// <summary>
        /// Get a file by its url for Blender: an image (a texture, a reference picture) or a model (glb, gltf, obj, fbx, stl, ply) is copied
        /// to a local folder, its path is returned for the tool that executes Python (ex: bpy.data.images.load(path), bpy.ops.import_scene.gltf(filepath=path)).
        /// The urls of uploaded files, of other tools' results and public http(s) urls can be read.
        /// </summary>
        /// <param name="args">The url of the file</param>
        /// <param name="request">The request</param>
        /// <returns>The local path of the file and its size</returns>
        [AiTool("📂")]
        public Task<String> LoadFile(BlenderLoadFileArgs args, HttpServerRequest request)
            => BlenderAgentTools.Load(args, request, "BlenderExecuteCode");

        /// <summary>
        /// Execute Python code in Blender (Blender 5.x API, running headless in background mode: there is no viewport, no UI and no screen context).
        /// Use it for anything the other tools can't do: modeling with bmesh or modifiers, geometry nodes, animation, procedural textures and node setups,
        /// lighting and world settings, importing, rendering animations etc.
        /// The modules bpy, mathutils and math are imported. Text printed by the code is returned, so is the value of a variable named "result".
        /// Write files that the user should get (images, videos, exports) to the folder in the variable OUTPUT_DIR, their urls are returned.
        /// The scene is saved after the code has run (also if it fails).
        /// Prefer bpy.data and direct property access over bpy.ops where possible (operators that need a viewport fail).
        /// </summary>
        /// <param name="p">The code</param>
        /// <param name="request">The request</param>
        /// <returns>The output, the result, any error (with a traceback) and the urls of the files written to OUTPUT_DIR</returns>
        [WebApi]
        [AiTool("🐍")]
        public async Task<BlenderCodeResult> ExecuteCode(BlenderCodeParams p, HttpServerRequest request)
        {
            var r = await Run(request, "execute", p).ConfigureAwait(false);
            var res = new BlenderCodeResult
            {
                Success = r.Ok,
                Files = r.Files,
            };
            if (r.Ok)
            {
                var o = r.Result as JsonObject;
                res.Output = o?["output"]?.ToString();
                var v = o?["result"];
                res.Result = v?.ToJsonString();
            }
            else
            {
                var resp = r.Response;
                res.Error = r.Error;
                res.Trace = resp["trace"]?.ToString();
                res.Output = resp["output"]?.ToString();
            }
            return res;
        }


        /// <summary>
        /// Replace the Blender scene with a new scene: the Blender default scene (a cube, a camera and a light) or an empty scene.
        /// All objects, materials etc of the current scene are lost.
        /// </summary>
        /// <param name="p">The new scene settings</param>
        /// <param name="request">The request</param>
        /// <returns>Information about the new scene</returns>
        [WebApi]
        [AiTool("🧊🆕")]
        public async Task<BlenderSceneInfo> NewScene(BlenderNewSceneParams p, HttpServerRequest request)
            => (await Run(request, "new_scene", p).ConfigureAwait(false)).GetOrThrow<BlenderSceneInfo>();

    }

}
