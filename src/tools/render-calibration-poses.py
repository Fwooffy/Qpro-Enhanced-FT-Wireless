#!/usr/bin/env python3
"""Render tongue calibration guides from an explicitly supplied MakeHuman rig.

Host Python reads the public prompt catalogs; Blender consumes their JSON plan,
so Blender does not need OpenCV or the Companion runtime. No face captures,
installed Blender preferences or active sessions are read or modified. The
authoring rig must contain MakeHuman CC0 core geometry (base, tongue01 and
teeth_base); the rig itself is never bundled with the rendered guide images.
MakeHuman core assets: https://static.makehumancommunity.org/about/license.html
Images illustrate pose intent, not measured anatomy or captured people.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
from pathlib import Path
import subprocess
import sys
import tempfile


VERSION = 6
SIZE = (640, 420)
RING_SIZE = 64


def descriptor(prompt):
    text = (prompt.name + ' ' + prompt.context).lower()
    targets = prompt.targets
    visible = float(targets.get('visibility', 0.0)) >= 0.5
    result = {
        'visible': visible,
        'extension': round(
            float(targets.get('extension', 0.75 if visible else 0.0)), 3
        ),
        'horizontal': round(float(targets.get('horizontal', 0.0)), 3),
        'vertical': round(float(targets.get('vertical', 0.0)), 3),
        'curl': round(
            float(targets.get('curl_up', 0.0))
            - float(targets.get('bend_down', 0.0)),
            3,
        ),
        'jaw': 0.085 if visible else 0.012,
        'purse': 1.0,
        'smile': 0.0,
        'teeth': visible,
        'lower_teeth': False,
        'press': False,
        'mouth_shift': 0.0,
        'cheeks': 0.0,
    }
    if any((t in text for t in ('jaw half', 'half open'))):
        result['jaw'] = 0.115
    elif any((t in text for t in (
        'jaw wide', 'jaw fully', 'open mouth', 'open-mouth',
        'open jaw', 'speech: ah',
    ))):
        result['jaw'] = 0.155
    elif any((t in text for t in ('parted', 'jaw motion', 'jaw-motion'))):
        result['jaw'] = 0.045
    if 'smile' in text or 'speech: ee' in text:
        result['smile'] = 0.9
        if any(word in text for word in ('slight', 'small', 'gently')):
            result['smile'] = 0.4
        result['jaw'] = 0.085 if visible or 'teeth' in text or 'parted' in text else 0.014
    if any((t in text for t in ('rounded', 'funnel', 'speech: oh', 'pucker', 'kiss'))):
        result['purse'] = 0.52
        result['jaw'] = 0.14
        if 'pucker' in text or 'kiss' in text:
            result.update(jaw=0.008, teeth=False)
    if 'teeth' in text:
        result['teeth'] = True
        if visible and 'smile' not in text:
            result['showUpperTeeth'] = True
    if "jaw fully" in text or "jaw wide" in text or "speech: ah" in text:
        result['jaw'] = .29
    if not visible and result['smile'] and result['teeth']:
        result['jaw'] = .04
    if visible and result['extension'] <= .25 and result['jaw'] == .085:
        result['jaw'] = .065
    if 'lower lip down' in text:
        result.update(jaw=0.065, lower_teeth=True, teeth=True)
    if 'pressed lips' in text or 'lip press' in text:
        result.update(jaw=0.003, teeth=False, press=True)
    if 'closed' in text and (not visible):
        result.update(jaw=0.006, teeth=False)
    if visible and ('closed lips' in text or 'lips closed' in text):
        result['jaw'] = 0.035
    if 'cheek' in text:
        if 'puff' in text or 'pump' in text:
            result['cheeks'] = 0.8
        elif 'suck' in text:
            result.update(cheeks=-.95, purse=.78)
    if not visible:
        if 'mouth left' in text:
            result['mouth_shift'] = 0.087
        if 'mouth right' in text:
            result['mouth_shift'] = -0.087
    return result


def guide_view(shape):
    if shape["curl"]:
        return "side"
    if shape["vertical"] and not shape["horizontal"]:
        return "three-quarter"
    return "front"


def make_plan(source, pilot=False, private_plan=None, expression_pilot=False):
    if str(source) not in sys.path:
        sys.path.insert(0, str(source))
    import tongue_still_capture as capture
    catalogs = {
        'full': capture.TONGUE_STILL_PROMPTS,
        'quick': capture.TONGUE_REFINEMENT_PROMPTS,
        'corrections': capture.TONGUE_CORRECTION_PROMPTS,
        'arc': capture.TONGUE_ARC_PROMPTS,
    }
    if private_plan is not None:
        payload = json.loads(private_plan.read_text(encoding='utf-8'))
        catalogs = {'private': [capture.TongueStillPrompt(**item) for item in payload['prompts']]}
    poses = {}
    jobs = {}
    catalog_keys = {}
    metadata = {}
    for name, prompts in catalogs.items():
        catalog_keys[name] = []
        for prompt in prompts:
            key = capture.pose_example_key(prompt)
            shape = descriptor(prompt)
            geometry_key = hashlib.sha256(
                json.dumps(shape, sort_keys=True, separators=(',', ':')).encode()
            ).hexdigest()[:24]
            filename = geometry_key + '.jpg'
            poses[key] = filename
            catalog_keys[name].append(key)
            metadata[key] = {
                'name': prompt.name,
                'context': prompt.context,
                'instruction': prompt.instruction,
                'minimumCaptures': prompt.minimum_captures,
                'recommendedCaptures': prompt.recommended_captures,
                'view': guide_view(shape),
                'targets': prompt.targets,
            }
            jobs[geometry_key] = {'filename': filename, 'shape': shape}
    if pilot:
        selected = []
        candidates = catalog_keys.get('quick', []) + catalog_keys.get('full', [])
        wanted_names = (
            'Neutral, lips closed', 'Straight tongue, 25%', 'Tongue upper-left',
            'Tongue up', 'Tongue lower-right',
        )
        if expression_pilot:
            wanted_names = (
                'Neutral, lips closed', 'Smile, lips closed',
                'Smile, teeth visible', 'Slight smile, tongue hidden',
                'Pucker', 'Funnel / O', 'Pressed lips', 'Teeth / lower lip down',
                'Tongue tip with rounded lips', 'Straight tongue, 25%',
                'Bend tongue downward', 'Curl tongue upward', 'Tongue upper-left',
            )
            candidates = list(poses)
            if private_plan is not None:
                wanted_names = (
                    'Hidden: relaxed, lips closed', 'Hidden: relaxed parted',
                    'Barely visible: relaxed parted', 'Quarter tip: relaxed parted',
                    'Barely visible: teeth smile', 'Barely visible: rounded O',
                    'Pressed lips', 'Teeth / lower lip down',
                )
        for wanted in wanted_names:
            key = next(
                (key for key in candidates if metadata[key]['name'] == wanted),
                None,
            )
            if key is not None:
                selected.append(key)
        if not selected:
            selected = list(poses)[:4]
        poses = {key: poses[key] for key in selected}
        files = set(poses.values())
        jobs = {key: value for key, value in jobs.items() if value['filename'] in files}
        metadata = {key: value for key, value in metadata.items() if key in poses}
        catalog_keys = {
            name: [key for key in keys if key in poses]
            for name, keys in catalog_keys.items()
        }
    index = {
        'schemaVersion': 1,
        'generatorVersion': VERSION,
        'imageSize': list(SIZE),
        'poses': poses,
        'catalogs': catalog_keys,
        'viewConvention': (
            'The front view mirrors the wearer. Side and three-quarter views '
            'illustrate bends and vertical movement with no sideways reach.'
        ),
        'provenance': (
            'MakeHuman CC0 core base, tongue01 and teeth_base geometry; '
            'original shader materials, swept tongue and pose deformation. No face captures '
            'or third-party textures. External authoring rig is not bundled.'
        ),
        'sourceLicence': 'CC0-1.0 (MakeHuman core geometry)',
        'sourceAttribution': (
            'MakeHuman Community; Data Collection AB, Joel Palmius and '
            'Jonas Hauquier. Core assets released as CC0 in September 2020.'
        ),
        'sourceUrl': 'https://static.makehumancommunity.org/about/license.html',
        'semantics': (
            'Representative pose-intent examples; not anatomical measurements '
            'or calibrated headset images.'
        ),
        'format': 'JPEG quality 93, opaque dark teal background',
        'poseMetadata': metadata,
    }
    return {
        'index': index, 'jobs': list(jobs.values()),
        'size': list(SIZE), 'pilot': pilot,
    }


def tongue_surface(leading_y, reference, aperture_height, shape):
    """Sweep a rounded tongue out of the aperture in rig-local metres.

    The centreline only turns once clear of the lips. Transport the full
    cross-section in the bend plane, without rolling it on diagonals.
    """
    import numpy as np

    reach = float(shape["extension"])
    lateral, vertical, curl = (float(shape[name]) for name in ("horizontal", "vertical", "curl"))
    tilt = np.array([lateral, 0., vertical])
    magnitude = np.linalg.norm(tilt)
    raised_diagonal = vertical > 0 and lateral != 0 and not curl
    if magnitude:
        normal = tilt / magnitude
    else:
        normal = np.array([0., 0., 1.])
    forward = np.array([0., -1., 0.])
    length = .035 * reach ** 1.25 + .011 * min(1., magnitude)
    if raised_diagonal:
        # A fixed bend length made the quick and full diagonals nearly
        # identical. Give the tip room to clear the upper lip on the way up.
        strength = max(abs(lateral), vertical)
        length += .013 * strength
    if curl:
        length += .008
    if reach < .15:
        length = max(.0008, .014 * reach)
    outside = np.linspace(0, 1, 81)
    distance = np.concatenate((np.linspace(-.044, 0, 33)[:-1], length * outside))
    t = np.clip(distance / length, 0, 1)
    if curl:
        # The arch and tip point in opposite directions on the two curl cards.
        turn = np.clip((t - .26) / .74, 0, 1)
        angle = curl * (1.18 * turn * turn * (3 - 2 * turn) - .22 * np.sin(np.pi * t))
    elif raised_diagonal:
        # Start upward from the middle of the mouth, then turn the free
        # tip toward the requested side. Keep the two sides mirrored.
        turn = t * t * (3 - 2 * t)
        pitch = math.atan2(1.05 * vertical, abs(lateral))
        pitch = np.clip(pitch + .70 * (.68 - turn), 0, np.pi / 2)
        normal = np.column_stack((
            np.sign(lateral) * np.cos(pitch), np.zeros_like(t), np.sin(pitch),
        ))
        angle = 1.44 * math.sqrt(strength) * (t + .12 * np.sin(np.pi * t))
    elif magnitude:
        angle = min(1.48, 1.54 * magnitude) * (t + .085 * np.sin(np.pi * t))
    else:
        # Let a straight tongue settle onto the lower lip as it extends.
        angle = -.34 * reach * t

    cos, sin = np.cos(angle)[:, None], np.sin(angle)[:, None]
    tangent = cos * forward + sin * normal
    step = np.diff(distance)[:, None] * (tangent[1:] + tangent[:-1]) * .5
    center = np.vstack((np.zeros(3), np.cumsum(step, axis=0)))
    center -= center[np.searchsorted(distance, 0)]
    drop = shape.get("sliverDrop", .28) if reach < .15 else shape.get("extensionDrop", .08)
    base_shift = .001 if raised_diagonal else .003
    center += [reference[0] + base_shift * lateral, leading_y - .0003,
               reference[2] - aperture_height * drop]

    # The body narrows gently between the teeth. A half-ellipsoid closes
    # the tip smoothly, even when only a sliver should extend past the lip.
    width_factor = shape.get("tipWidth", min(1., shape["purse"] * 1.12, .52 + reach * .94))
    radius = .011 + .005 * max(0., 1 - 2 * reach)
    cap = np.clip((distance - length + radius) / radius, 0, 1)
    taper = np.sqrt(np.maximum(0., 1 - cap ** 2))
    root = np.clip((-distance - .010) / .028, 0, 1)
    root = root * root * (3 - 2 * root)
    free = np.clip(distance / .009, 0, 1)
    free = free * free * (3 - 2 * free)
    body = t * t * (3 - 2 * t)
    width = ((.0122 - .0015 * body) * width_factor + .003 * root) * taper
    if raised_diagonal:
        width *= 1 - .17 * body
    at_lip = min(.0038, aperture_height * .34)
    free_thickness = .0033 if curl else .0041
    thickness = ((1 - free) * at_lip + free * free_thickness + .002 * root) * taper
    count = RING_SIZE
    phase = 2 * np.pi * np.arange(count) / count
    x = width[:, None] * np.cos(phase)
    z = thickness[:, None] * np.sin(phase)
    # A shallow median groove and a rounded underside keep the dorsal
    # surface legible in the front view, including the fully raised poses.
    z -= thickness[:, None] * .18 * np.maximum(0., np.sin(phase)) ** 28
    section = np.stack((x, np.zeros_like(x), z), axis=2)
    offset = (cos - 1) * normal - sin * forward
    axes = np.broadcast_to(normal, tangent.shape)
    projection = (section * axes[:, None, :]).sum(axis=2, keepdims=True)
    rings = center[:, None, :] + section + projection * offset[:, None, :]

    # Each pole has one vertex. Coincident end rings leave degenerate
    # triangles and a visible seam when Blender interpolates their normals.
    vertices = np.vstack((rings[:-1].reshape(-1, 3), center[-1], center[0]))
    tip, base = len(vertices) - 2, len(vertices) - 1
    a = np.arange(tip - count)
    b = np.where(a % count == count - 1, a + 1 - count, a + 1)
    rim = np.arange(count)
    following = np.roll(rim, -1)
    faces = np.vstack((
        np.column_stack((a, b, b + count)), np.column_stack((a, b + count, a + count)),
        np.column_stack((rim + tip - count, following + tip - count, np.full(count, tip))),
        np.column_stack((following, rim, np.full(count, base))),
    )).astype(np.int32)
    if not np.isfinite(vertices).all():
        raise ValueError("Invalid tongue surface")
    return vertices, faces


def run_blender(
    plan_path, output, makehuman_rig, stereo_renderer=None, camera_profile=None,
    adjust_face=None, adjust_tongue=None,
):
    import bpy
    from mathutils import Vector
    import numpy as np

    plan = json.loads(plan_path.read_text(encoding="utf-8"))
    output.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.open_mainfile(filepath=str(makehuman_rig.resolve()), use_scripts=False)
    objects = {"skin": bpy.data.objects["Human"],
               "tongue": bpy.data.objects["Human.tongue01"],
               "teeth": bpy.data.objects["Human.teeth_base"]}
    rig = bpy.data.objects["Human.rig"]

    def evaluated(obj):
        instance = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
        data = instance.to_mesh()
        data.calc_loop_triangles()
        vertices = np.asarray([tuple(instance.matrix_world @ v.co)
                               for v in data.vertices], dtype=np.float64)
        faces = np.asarray([tuple(t.vertices) for t in data.loop_triangles], dtype=np.int32)
        groups = [[(g.group, g.weight) for g in v.groups] for v in data.vertices]
        instance.to_mesh_clear()
        return vertices, faces, groups

    for bone in rig.pose.bones:
        bone.rotation_mode = "XYZ"
        bone.rotation_euler = (0, 0, 0)
        bone.location = (0, 0, 0)
    bpy.context.view_layer.update()
    neutral, _, groups = evaluated(objects["skin"])
    lip_group = objects["skin"].vertex_groups["lips"].index
    lip_ids = np.asarray([i for i, row in enumerate(groups)
                          if any(g == lip_group and w > .01 for g, w in row)])
    central = lip_ids[np.abs(neutral[lip_ids, 0]) < .002]
    rig.pose.bones["jaw"].rotation_euler.x = math.radians(7)
    bpy.context.view_layer.update()
    opened, _, _ = evaluated(objects["skin"])
    dz = opened[:, 2] - neutral[:, 2]
    upper = central[np.abs(dz[central]) < .0001]
    lower = central[dz[central] < -.001]
    upper = upper[np.argsort(neutral[upper, 2])[:3]]
    lower = lower[np.argsort(-neutral[lower, 2])[:3]]
    if not len(upper) or not len(lower):
        raise ValueError("MakeHuman rig lacks identifiable central lip landmarks")

    def extract_pose(shape):
        for bone in rig.pose.bones:
            bone.rotation_euler = (0, 0, 0)
            bone.location = (0, 0, 0)
        jaw_degrees = shape["jaw"] * 55
        if not shape["visible"] and shape["jaw"] < .02:
            jaw_degrees = -1.4 if not shape["press"] else -1.8
        rig.pose.bones["jaw"].rotation_euler.x = math.radians(jaw_degrees)
        bpy.context.view_layer.update()
        skin, skin_faces, _ = evaluated(objects["skin"])
        tongue, tongue_faces, _ = evaluated(objects["tongue"])
        teeth, teeth_faces, _ = evaluated(objects["teeth"])
        center = (skin[upper].mean(0) + skin[lower].mean(0)) / 2
        relative = skin - center
        influence = np.exp(
            -(relative[:, 0] / .044) ** 4
            - (relative[:, 2] / np.where(relative[:, 2] > 0, .016, .024)) ** 4
            - (np.maximum(relative[:, 1], 0) / .040) ** 4
        )
        corner = np.clip(np.abs(relative[:, 0]) / .026, 0, 1)
        skin[:, 0] += influence * relative[:, 0] * (
            shape["purse"] - 1 + shape["smile"] * .19
        )
        # Keep the bony landmarks still when a pose calls for one side.
        lip_band = np.exp(-(relative[:, 0] / .040) ** 4
                          - (relative[:, 2] / .012) ** 4
                          - (np.maximum(relative[:, 1], 0) / .030) ** 4)
        skin[:, 0] -= lip_band * shape["mouth_shift"] * .1
        skin[:, 1] -= influence * .012 * (1 - shape["purse"])
        skin[:, 2] += influence * shape["smile"] * .0068 * corner ** 2
        if shape["lower_teeth"]:
            lower_weight = np.clip(-relative[:, 2] / .003, 0, 1)
            skin[:, 2] -= influence * lower_weight * .0065
        if shape["press"]:
            skin[:, 2] -= influence * relative[:, 2] * .22
            skin[:, 1] -= influence * .001
        if shape["cheeks"]:
            # Cheek volume changes the silhouette as well as the front surface.
            side = np.abs(relative[:, 0])
            cheek = np.exp(-((side - .048) / .024) ** 2
                           - ((relative[:, 2] - .001) / .024) ** 2
                           - ((relative[:, 1] - .017) / .042) ** 2)
            skin[:, 0] += shape["cheeks"] * np.tanh(relative[:, 0] / .020) * .010 * cheek
            skin[:, 1] -= shape["cheeks"] * .014 * cheek
            if shape["cheeks"] < 0:
                dimple = np.exp(-((side - .042) / .012) ** 2
                                - ((relative[:, 2] + .003) / .012) ** 2
                                - (relative[:, 1] / .050) ** 2)
                skin[:, 1] += .006 * dimple
        if shape["teeth"] and (shape["smile"] or shape.get("showUpperTeeth")):
            top = .5 + .5 * np.tanh(relative[:, 2] / .0018)
            # Matched cards vary only tongue reach, including the hidden pose.
            lift = .007 if shape["visible"] or shape.get("fixedHead") else .0078
            skin[:, 2] += influence * top * lift * (1 - .24 * corner)
        if shape["purse"] < .9 and shape["jaw"] > .08:
            # Round the aperture at the corners, keeping the motion local.
            skin[:, 2] += lip_band * relative[:, 2] * .22
        if adjust_face is not None:
            adjust_face(skin, relative, shape)
        leading = float(skin[lip_ids, 1].min())
        reference = (skin[upper].mean(0) + skin[lower].mean(0)) / 2
        reference[1] = min(float(skin[upper, 1].mean()),
                           float(skin[lower, 1].mean()))
        if shape["visible"]:
            aperture_height = max(
                .001, float(skin[upper, 2].mean() - skin[lower, 2].mean())
            )
            tongue, tongue_faces = tongue_surface(
                leading, reference, aperture_height, shape
            )
            if adjust_tongue is not None:
                adjust_tongue(tongue, tongue_faces, leading, shape)
        def local(vertices):
            origin = reference.copy()
            if shape.get("fixedHead") or shape["mouth_shift"]:
                origin[0] = center[0]
            delta = vertices - origin
            return np.column_stack((-delta[:, 0], -delta[:, 1], delta[:, 2])) * 10
        return {
            "skin": local(skin), "skin_faces": skin_faces,
            "tongue": local(tongue), "tongue_faces": tongue_faces,
            "teeth": local(teeth), "teeth_faces": teeth_faces,
            "lips": lip_ids, "shape": shape,
        }

    # Evaluate every pose while the stock rig still exists. The display and
    # stereo camera renders below consume these exact same frozen vertices.
    geometry = {job["filename"]: extract_pose(job["shape"]) for job in plan["jobs"]}
    sample = next((geometry[job["filename"]] for job in plan["jobs"]
                   if job["shape"]["visible"] and job["shape"]["extension"] == .25
                   and not job["shape"]["horizontal"] and not job["shape"]["vertical"]), None)

    def material(name, color, roughness=.5, subsurface=0):
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        node = mat.node_tree.nodes.get("Principled BSDF")
        node.inputs["Base Color"].default_value = (*color, 1)
        node.inputs["Roughness"].default_value = roughness
        node.inputs["Subsurface Weight"].default_value = subsurface
        if name in ("skin", "tongue"):
            noise = mat.node_tree.nodes.new("ShaderNodeTexNoise")
            noise.inputs["Scale"].default_value = 220 if name == "skin" else 143
            noise.inputs["Detail"].default_value = 2
            bump = mat.node_tree.nodes.new("ShaderNodeBump")
            bump.inputs["Strength"].default_value = .08 if name == "skin" else .33
            bump.inputs["Distance"].default_value = .0008 if name == "skin" else .002
            mat.node_tree.links.new(noise.outputs["Fac"], bump.inputs["Height"])
            mat.node_tree.links.new(bump.outputs["Normal"], node.inputs["Normal"])
        return mat

    def mesh(name, vertices, faces, mat):
        data = bpy.data.meshes.new(name)
        data.from_pydata(vertices.tolist() if hasattr(vertices, "tolist") else vertices,
                         [], faces.tolist() if hasattr(faces, "tolist") else faces)
        data.update()
        obj = bpy.data.objects.new(name, data)
        bpy.context.collection.objects.link(obj)
        data.materials.append(mat)
        for polygon in data.polygons:
            polygon.use_smooth = True
        if name == "MakeHuman CC0 face":
            modifier = obj.modifiers.new("Smooth facial contours", "SUBSURF")
            modifier.levels = modifier.render_levels = 1
        return obj

    def reset_scene():
        bpy.ops.object.select_all(action="SELECT")
        bpy.ops.object.delete(use_global=False)
        for collection in (bpy.data.meshes, bpy.data.materials, bpy.data.curves,
                           bpy.data.cameras, bpy.data.lights):
            for block in list(collection):
                if block.users == 0:
                    collection.remove(block)

    def display_meshes(data):
        skin_mat = material("skin", (.52, .30, .205), .57, .06)
        interior = material("oral cavity", (.018, .005, .008), .8)
        tongue_mat = material("tongue", (.409, .061, .081), .46, .040)
        teeth_mat = material("enamel", (.65, .615, .55), .31)
        skin = mesh("MakeHuman CC0 face", data["skin"], data["skin_faces"], skin_mat)
        # Blend lip colour smoothly over mesh vertices. Per-face materials
        # create a conspicuous jagged border on the original triangle topology.
        weight = np.zeros(len(data["skin"]), dtype=np.float32)
        weight[data["lips"]] = 1
        faces = data["skin_faces"]
        edges = np.concatenate((faces[:, [0, 1]], faces[:, [1, 2]], faces[:, [2, 0]]))
        degree = np.zeros(len(weight), dtype=np.float32)
        np.add.at(degree, edges[:, 0], 1)
        np.add.at(degree, edges[:, 1], 1)
        for _ in range(4):
            adjacent = np.zeros_like(weight)
            np.add.at(adjacent, edges[:, 0], weight[edges[:, 1]])
            np.add.at(adjacent, edges[:, 1], weight[edges[:, 0]])
            weight = .6 * weight + .4 * adjacent / np.maximum(degree, 1)
        attribute = skin.data.attributes.new("LipTint", "FLOAT", "POINT")
        attribute.data.foreach_set("value", weight)
        nodes = skin_mat.node_tree.nodes
        tint = nodes.new("ShaderNodeAttribute")
        tint.attribute_name = "LipTint"
        mix = nodes.new("ShaderNodeMixRGB")
        mix.inputs[1].default_value = (.52, .30, .205, 1)
        mix.inputs[2].default_value = (.385, .103, .088, 1)
        skin_mat.node_tree.links.new(tint.outputs["Fac"], mix.inputs[0])
        skin_mat.node_tree.links.new(
            mix.outputs[0], nodes.get("Principled BSDF").inputs["Base Color"]
        )
        mesh("Tongue", data["tongue"], data["tongue_faces"], tongue_mat)
        if data["shape"]["visible"] or data["shape"]["jaw"] >= .02:
            mesh("MakeHuman CC0 teeth", data["teeth"], data["teeth_faces"], teeth_mat)
        # Original shader materials replace all imported materials/textures.
        mesh("oral rear shadow", [(-.30, -.45, -.18), (.30, -.45, -.18),
                                   (.30, -.45, .18), (-.30, -.45, .18)],
             [(0, 1, 2, 3)], interior)

    def configure_guide(shape):
        background = material("teal backdrop", (.009, .028, .036), 1)
        mesh("teal backdrop", [(-5, -1, -5), (5, -1, -5),
                               (5, -1, 5), (-5, -1, 5)], [(0, 1, 2, 3)], background)
        camera_data = bpy.data.cameras.new("mirrored front guide")
        camera = bpy.data.objects.new("mirrored front guide", camera_data)
        bpy.context.collection.objects.link(camera)
        straight = shape["visible"] and not any(shape[key] for key in ("horizontal", "vertical", "curl"))
        # Paired examples share one camera. In the general guide the profile
        # reveals curl, and a slightly higher angle distinguishes straight reaches.
        view = guide_view(shape)
        if shape.get("fixedHead"):
            camera.location = (0, 2.8, 1.08)
        elif view == "side":
            camera.location = (3.9, 2.5, .40)
        elif straight:
            camera.location = (0, 2.8, 1.02)
        elif shape["vertical"] > 0 and shape["horizontal"]:
            camera.location = (0, 2.8, .07)
        elif view == "three-quarter":
            camera.location = (1.7, 2.8, .15 if shape["vertical"] > 0 else .64)
        else:
            camera.location = (0, 2.8, .18 if shape["vertical"] > 0 or not shape["visible"] else .44)
        camera.rotation_euler = (
            (Vector((0, .01, -.012)) - camera.location)
            .to_track_quat("-Z", "Y").to_euler()
        )
        camera_data.type = "ORTHO"
        camera_data.ortho_scale = 1.60 if shape["cheeks"] else 1.30
        bpy.context.scene.camera = camera
        for name, location, energy, size, color in (
            ("warm key", (-.8, 1.5, 1.2), 69, 1.15, (1, .91, .84)),
            ("soft fill", (.85, 1, .4), 23, 1.3, (.74, .88, 1)),
            ("bounce", (.3, 1.3, -.46), 9, 1.05, (1, .80, .70)),
            ("teal rim", (.7, -.35, .7), 42, .9, (.43, .92, 1)),
        ):
            light_data = bpy.data.lights.new(name, "AREA")
            light_data.energy = energy
            light_data.shape = "DISK"
            light_data.size = size
            light_data.color = color
            light = bpy.data.objects.new(name, light_data)
            bpy.context.collection.objects.link(light)
            light.location = location
            light.rotation_euler = (
                (Vector((0, 0, 0)) - light.location)
                .to_track_quat("-Z", "Y").to_euler()
            )

    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.samples = 24
    scene.cycles.use_denoising = True
    scene.cycles.max_bounces = 4
    scene.cycles.sample_clamp_indirect = 4.0
    scene.render.resolution_x, scene.render.resolution_y = plan["size"]
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "JPEG"
    scene.render.image_settings.color_mode = "RGB"
    scene.render.image_settings.quality = 93
    scene.render.film_transparent = False
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.look = "AgX - Medium High Contrast"
    scene.world.use_nodes = True
    scene.world.node_tree.nodes.get("Background").inputs[0].default_value = (.025, .06, .075, 1)
    scene.world.node_tree.nodes.get("Background").inputs[1].default_value = .25
    for number, job in enumerate(plan["jobs"], 1):
        reset_scene()
        display_meshes(geometry[job["filename"]])
        configure_guide(job["shape"])
        scene.render.filepath = str(output / job["filename"])
        bpy.ops.render.render(write_still=True)
        print(f"GUIDE_RENDER {number}/{len(plan['jobs'])} {job['filename']}", flush=True)
        if plan.get('pilot') and (
            job['shape']['horizontal'] or job['shape']['vertical']
        ):
            camera = scene.camera
            camera.location = (.9, 2.8, .40)
            camera.rotation_euler = (
                (Vector((0, .01, -.012)) - camera.location)
                .to_track_quat('-Z', 'Y').to_euler()
            )
            scene.render.filepath = str(output / ('review-3quarter-' + job['filename']))
            bpy.ops.render.render(write_still=True)
    index = plan["index"]
    index["blenderVersion"] = bpy.app.version_string
    index["sourceRigSha256"] = hashlib.sha256(makehuman_rig.read_bytes()).hexdigest()
    index["imageSha256"] = {
        job["filename"]: hashlib.sha256((output / job["filename"]).read_bytes()).hexdigest()
        for job in plan["jobs"]
    }
    (output / "index.json").write_text(
        json.dumps(index, indent=2, sort_keys=True) + "\n", encoding="utf-8"
    )

    if sample is not None and stereo_renderer is not None and camera_profile is not None:
        # Review-only stereo renders live outside distributable guide assets.
        review = output / "camera-samples"
        review.mkdir(exist_ok=True)
        combined = np.concatenate((sample["skin"], sample["tongue"], sample["teeth"]))
        np.savez_compressed(
            review / "same-posed-mesh.npz", vertices=combined.astype(np.float32),
            skin_faces=sample["skin_faces"],
            tongue_faces=(sample["tongue_faces"] + len(sample["skin"])).astype(np.int32),
            teeth_faces=(
                sample["teeth_faces"] + len(sample["skin"]) + len(sample["tongue"])
            ).astype(np.int32),
        )
        frame = {
            "sample_id": 0, "identity_seed": 1, "split": "review", "pose": "Straight tongue, 25%",
            "identity": {"skin": .48, "lip": .25, "tongue": .45, "fit_x": 0,
                         "fit_z": 0, "camera_distance": 1},
            "controls": {"extension": .25, "horizontal": 0, "vertical": 0},
            "gnm_mesh": "same-posed-mesh.npz",
            "geometrySource": "MakeHuman CC0; identical guide pose vertices",
            "render_seed": 411,
            "appearance": {
                "light_energy": 4, "light_x": 0,
                "noise_sigma": .6, "exposure": 0,
            },
            "leftImage": "left.png", "rightImage": "right.png",
        }
        manifest = {
            "schemaVersion": 1,
            "imageSize": 400,
            "frames": [frame],
            "requiresCalibratedRendering": True,
            "releasePromotionAllowed": False,
            "limitations": [
                "Review-only synthetic stereo pair; same posed guide mesh, "
                "not a real camera feed."
            ],
        }
        (review / "manifest.json").write_text(json.dumps(manifest, indent=2))
        import importlib.util
        sys.path.insert(0, str(stereo_renderer.parent.resolve()))
        spec = importlib.util.spec_from_file_location("qpro_review_stereo_renderer", stereo_renderer)
        renderer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(renderer)
        sys.argv = [
            str(stereo_renderer), "--", str(review / "manifest.json"),
            "--quest-profile", str(camera_profile),
        ]
        renderer.main()
    return geometry



def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--blender', type=Path)
    parser.add_argument('--makehuman-rig', type=Path, required=True)
    parser.add_argument('--stereo-renderer', type=Path)
    parser.add_argument('--camera-profile', type=Path)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--pilot', action='store_true')
    parser.add_argument(
        '--pilot-expressions', action='store_true',
        help='Render a bounded expression, curl and tiny-tip review set',
    )
    parser.add_argument(
        '--private-plan', type=Path,
        help='Optional separate private output only; never put private plans in shipped assets',
    )
    parser.add_argument('--blender-plan', type=Path, help=argparse.SUPPRESS)
    args = parser.parse_args(sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else None)
    if args.blender_plan is not None:
        run_blender(
            args.blender_plan, args.output.resolve(), args.makehuman_rig,
            args.stereo_renderer, args.camera_profile,
        )
        return 0
    if args.blender is None or not args.blender.is_file():
        parser.error('--blender must point to a portable Blender executable')
    source = Path(__file__).resolve().parents[1]
    if not args.makehuman_rig.is_file():
        parser.error('--makehuman-rig must be an author-supplied MakeHuman CC0 rig file')
    if bool(args.stereo_renderer) != bool(args.camera_profile):
        parser.error('Review stereo requires both --stereo-renderer and --camera-profile')
    if args.camera_profile and args.output.resolve().is_relative_to(source / 'calibration-poses'):
        parser.error('Review-only camera samples must stay outside distributable assets')
    if args.private_plan and args.output.resolve().is_relative_to(source / 'calibration-poses'):
        parser.error(
            'Private-plan illustrations must be written outside the shipped calibration-poses folder'
        )
    plan = make_plan(
        source, args.pilot or args.pilot_expressions, args.private_plan,
        args.pilot_expressions,
    )
    with tempfile.TemporaryDirectory(prefix='qpro-pose-render-') as temporary:
        plan_path = Path(temporary) / 'plan.json'
        plan_path.write_text(json.dumps(plan), encoding='utf-8')
        result = subprocess.run(
            [
                str(args.blender), '--background', '--factory-startup',
                '--offline-mode', '--disable-autoexec', '--threads', '4', '--python-exit-code', '1',
                '--python', str(Path(__file__).resolve()), '--',
                '--blender-plan', str(plan_path),
                '--output', str(args.output.resolve()),
                '--makehuman-rig', str(args.makehuman_rig.resolve()),
                *(['--stereo-renderer', str(args.stereo_renderer.resolve()),
                   '--camera-profile', str(args.camera_profile.resolve())]
                  if args.stereo_renderer else []),
            ],
            check=False,
        )
    return result.returncode
if __name__ == '__main__':
    raise SystemExit(main())
