# Qpro Companion PDF guide

<!-- Quick-start print edition. Detailed instructions remain in RELEASE_INSTRUCTIONS.md and CONTROLLER_INPUT.md. Each H2 begins a page; the builder rejects overflow. -->

## Your first session

On **First-time setup**, choose **Native face and eyes** or **Native + extra tracking**. Press **Set up selected tracking**, then use **Continue** and **Back**.

1. Download **QproCompanion.V3.1.0.zip** from [Releases](https://github.com/Fwooffy/Qpro-Enhanced-FT-Wireless/releases). Choose **Extract All**, then open `QproFaceTracking.exe`. Keep the whole extracted folder together. GitHub's Source code archives are not the app.
2. In Quest **Settings > Hands & Eyes**, enable **Eye Tracking** and **Natural Facial Expressions**. Allow your streaming app to share eye and face data. Connect it to the PC and launch SteamVR through that app.
3. On **Connect your streaming app**, choose your **Streaming app**. Continue to **Connect to VRChat**. For **Direct to VRChat**, close VRCFaceTracking and any other face sender. Backup output is under **Other output options**.
4. Open VRChat and enable **Action Menu > OSC > Enabled**. Press **Check VRChat connection** in Companion. Use a face-tracking avatar and test a blink and smile in a mirror. A connection alone does not prove expressions work.

### Streaming app settings

| App | Enable on the headset |
| --- | --- |
| Virtual Desktop | **Streaming > Forward tracking data to PC**. Accept tracking-data sharing. |
| Steam Link | **Advanced Settings > OSC**, **Share eye tracking data** and **Share face tracking data**. Set **OSC Output Port** to **9015**. |

> [!TIP] Native tracking is automatic
> Native face and eyes stream automatically when the source and avatar are ready. **Start tracking** adds optional features. **Stop tracking** ends those extras while native forwarding continues. Close Companion to stop direct output. Use **Open facial tracking** on the final review to finish. The native path skips camera setup.

### What next?

[Camera setup](#add-camera-tracking) - [Features](#choose-your-features) - [Controllers](#hands-and-controllers) - [Models and updates](#models-and-updates) - [Help](#fix-a-problem)

## Add camera tracking

Camera tongue tracking and pupil dilation need a rooted Quest Pro, an ADB connection and Qpro's PC runtime. Ordinary native forwarding can work before this setup.

### Connect by USB first

1. Connect a data cable and keep the Quest awake. In its USB debugging prompt, choose **Always allow from this computer**, then **Allow**.
2. Open **First-time setup > Connect your Quest Pro**. Choose **USB cable**, then **Check USB connection**. Companion verifies and remembers the selected Quest Pro.
3. Allow **Shell / ADB Shell** in Magisk when prompted. If several Android USB devices are connected, disconnect the others during the first check.

For Wi-Fi, choose **Wireless ADB (Wi-Fi)**, enter your **Quest IP:port**, then **Connect to Quest**. If wireless is not enabled, keep USB attached and use **Wireless setup options > Enable from USB**. Successful connection means pairing is unnecessary. See the [full connection guide](https://github.com/Fwooffy/Qpro-Enhanced-FT-Wireless/blob/main/src/RELEASE_INSTRUCTIONS.md) for pairing and recovery.

### Install the runtime once

Open **First-time setup > Prepare extra tracking**. Under **GPU type for setup**, choose Automatic, NVIDIA, AMD Radeon or CPU only. Press **Install runtime** or **Install runtime + AMD ROCm**. Keep Companion open during the download. It installs its own Python and checks whether it can use the GPU.

### Start your chosen extras

Under **Facial tracking > Tongue settings**, select a **Tongue model**. Turn on **Tongue tracking (experimental)** or **Pupil dilation (relative camera estimate)** and press **Start tracking**. Check the model and processor in **Activity**. Stop tracking before changing models.

> [!TIP] Camera previews are optional
> **Preview tracking cameras** defaults off. Find it under **Facial tracking > Connection and camera settings**, beside **Camera FPS cap**. Hiding a preview does not stop tracking. Guided recording opens its own capture window.

Before closing Companion, stop tracking and wait for cleanup in Activity. Closing also stops the configured ADB server, which can disconnect other Android tools.

## Choose your features

Choose extras on **Facial tracking**, then press **Start tracking**.

| Feature | What to know |
| --- | --- |
| Tongue tracking (experimental) | Choose **Developer tongue model** or a personal model, then turn on the switch. |
| Pupil dilation (relative camera estimate) | Needs eye cameras and avatar pupil animation. In **Eye settings and guidance**, adjust **Pupil response**. This is an animation effect. |
| Boost both brows | Adjust **Overall boost** or expand **Left and right brow filters** to tune each side on the Direct route. |
| Individual cheek puff / Individual cheek suck | Open **Cheek adjustment details**. These controls emphasize the stronger side using native expressions. Stop restores native cheek values. |

In **Filters**, raise **Eye smoothing** gradually to steady Direct gaze. **0%** gives the fastest response. Choose a group or one expression under **Custom expression filters**. The graph previews sample movement. Enable the filter and press **Apply filter**. Individual settings take priority.

### Independent eye gaze + convergence

> [!WARNING] Use one independent gaze method at a time
> With an active gaze Magisk module detected, Hub gaze reads **provided by Magisk** and stays off and disabled. **Skip Check gaze setup and Prepare gaze.** Tongue, pupils and eyebrows work separately.

For the temporary Hub method, disable the gaze Magisk module and reboot first. Under **Facial tracking > Eye settings and guidance**, select **Open gaze setup**. Use **Check gaze setup**, then **Prepare gaze**. No manually supplied engine file is needed. Headset firmware support varies.

Applying or restoring Hub gaze can briefly freeze the headset while its tracking service restarts. **Stop tracking** reverses recorded Hub changes. It does not disable Magisk modules.

### If tracking feels slow

Under **Connection and camera settings > Processing profile**, try **Balanced** or **Low CPU**. Both reduce pupil updates. On CPU, Low CPU also skips direction work during confirmed tongue retraction. A verified GPU accelerates pupil filtering, with some CPU work remaining. Check **Activity > Tracking health**.

## Hands and controllers

These experimental features use **Virtual Desktop**. Verify ordinary empty-hand tracking in VRChat before adding Qpro's controller features.

| Where | Required settings |
| --- | --- |
| Quest **Settings > Hands & Eyes** | **Hand tracking** and **Automatically switch between controllers and hands** on. |
| **Singularity > AIO Tweaks** | **Simultaneous Hands & Controllers** on. Turn its separate **Frida Server** off. |
| Virtual Desktop **> Streaming** | **Forward tracking data to PC** and **Track controllers** on. For the initial check, **Emulate Index controllers** off. |
| VRChat **Main Menu > Controls** | **Avatars Use Finger Tracking** on. Use SteamVR VRChat. |

1. Finish PC runtime setup, then **close SteamVR**. On **Controllers**, choose **Controller setup**, then **Install hand/controller components**. Wait for completion.
2. Launch SteamVR through Virtual Desktop. On **Controllers**, press **Check hand/controller compatibility**. A ready result confirms the prechecks. Tracking startup still validates the actual runtime.
3. Enable **Hands + controllers** and press **Start tracking**. Check individual fingers on **both hands** while holding the controllers. Test normal movement and buttons too.

### Optional thumb-rest input

Enable **Touch Pro thumb-rest input** separately. Choose a **Thumb-rest mode**, then select Left, Right or Both under **Apply mode to**. **Trackpad** follows position. **Relative joystick** centers on first touch. **Swipe** scrolls at your chosen **Swipe sensitivity**. **Desktop mouse** moves the pointer.

Dashboard/VRChat bindings may need manual selection. See [controller setup, bindings and removal](https://github.com/Fwooffy/Qpro-Enhanced-FT-Wireless/blob/main/src/CONTROLLER_INPUT.md).

> [!WARNING] Stop if performance or stability worsens
> Press **Stop tracking** and wait for confirmed cleanup in **Activity**. Extra scrolling/clicks should stop. Your ordinary controls should work. If cleanup is unconfirmed, keep input off and follow the recovery message. Close SteamVR before uninstalling the add-on.

## Models and updates

### Improve tongue tracking

Start with **Developer tongue model**. **Mustachio** adds beard and moustache training and remains highly experimental.

1. Stop tracking. Choose the model in **Facial tracking > Tongue settings**. Open **Personalize** to preview the **Pose guide** before recording.
2. Pick **Quick refinement** for a short session, **Focused diagonals + facial hair** for targeted practice or **Full dataset** for a new model.
3. Left and right match your own sides. Press **Space** once per still and **Enter** for the next pose. **X** undoes a still. **Q** stops safely. Select the finished recording and train a copy.

<!-- pose examples -->

**Model manager** imports and exports `.qptonguemodel` files. Keep a backup before moving the app. Import working models from V2.0 onward. See the [full training guide](https://github.com/Fwooffy/Qpro-Enhanced-FT-Wireless/blob/main/src/RELEASE_INSTRUCTIONS.md).

### Update in place

Companion checks for stable releases at startup. Stop tracking and training. Choose **View update**, **Update**, then **Restart and update**. Companion updates in the **same folder**, preserving personal models, recordings, options and connections.

Direct upgrades from **V3.0.3 to V3.1.0** are supported. **Include prereleases (test builds)** defaults off. Check **Updates > Components** separately for module and runtime updates.

### Optional VRCFaceTracking backup

In **First-time setup > Connect to VRChat**, open **Other output options** and choose **VRCFaceTracking backup**. Close VRCFaceTracking and wait for **ModuleProcess** to exit. Press **Install Qpro backup module**. Reopen VRCFaceTracking, run the matching module and press **Check backup connection**.

To return to Direct, close VRCFaceTracking and select **Direct to VRChat**. For automatic startup, turn on **Settings > Launch with SteamVR** while SteamVR is running.

## Fix a problem

In **Activity**, green is normal, yellow a warning and red an error. Read the first error and its next step.

| Problem | Try this |
| --- | --- |
| USB missing / unauthorized | Keep the Quest awake, approve debugging and check the data cable. Retry **Check USB connection**. |
| Waiting for VRChat / no expressions | Check VRChat OSC, sharing, source and avatar. Close VRCFaceTracking for Direct. For Steam Link, check **9015** and competing receivers. |
| Camera buffer could not open / SHARED_MEMORY_FAILED | Stop tracking, reboot and reconnect the Quest. Allow Magisk **Shell / ADB Shell**, then retry. If it repeats, include `QproRuntime\questpro-live-relay.txt` with diagnostics. |
| Runtime install fails | Keep the error and use the relevant repair action. Native DLL errors may need Microsoft's x64 Visual C++ runtime. Do not delete the Qpro data folder. |
| Tongue/pupils lag or drop out | Check the model, backend and frame age in **Activity > Tracking health**. Close previews, then try Balanced/Low CPU for pupils or a known working tongue model. |

### Restore ordinary tracking

Close VRCFaceTracking and **ModuleProcess**, then use **Activity > Restore stock VRCFT** when available. It removes Qpro modules and restores verified source backups where their folders are free. Check the result before reopening VRCFaceTracking.

Under **Settings > Recovery > Gaze recovery tools**, **Recover Qpro gaze** restores a verified Qpro session's recorded state. **Reset legacy gaze** checks older sessions without a record. Magisk gaze must be disabled separately, followed by a reboot.

### Get help

Use **Copy diagnostics** or **Save log**. Include the first error, app version, Quest build, GPU, streaming app and USB/Wi-Fi. Review for personal details and keep captures private.

[Full setup and recovery guide](https://github.com/Fwooffy/Qpro-Enhanced-FT-Wireless/blob/main/src/RELEASE_INSTRUCTIONS.md) - [Controller guide](https://github.com/Fwooffy/Qpro-Enhanced-FT-Wireless/blob/main/src/CONTROLLER_INPUT.md) - [Report an issue](https://github.com/Fwooffy/Qpro-Enhanced-FT-Wireless/issues)

Based on [Qpro-Enhanced-FT by n0tmast3r](https://github.com/n0tmast3r/Qpro-Enhanced-FT/releases). Maintained by Fwooffy.
