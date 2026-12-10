<p align="center"><b>English</b> · <a href="security-and-privacy.es.md">Español</a></p>

# Security and privacy

Remote Shell gives your phone access to the terminals on your machine, so it is reasonable to ask how that access is protected. This page
explains it in plain words. It also serves as the app's privacy policy.

## The short version

- Your phone talks **directly** to your machine over SSH. There is no Remote Shell server, no account and no sign-up.
- The app has **no analytics, no tracking, no ads and no crash reporting** sent anywhere.
- Your terminal content stays between your phone and your machine. The only exception is a cloud voice or cloud dictation service
  that **you** choose to turn on, with **your own** API key.

## How the connection works

1. **The phone has its own key.** On first use the app creates an Ed25519 SSH key pair on the phone. The private key never
   leaves the phone: it is kept in the system's secure storage (the Keychain on iPhone, encrypted storage backed by the Android
   Keystore on Android) and is excluded from backups and transfers to a new phone.
2. **You verify the machine's identity.** The first time the app connects, it shows the machine's host key fingerprint and asks
   you to trust it. From then on that identity is pinned: if the host key changes, the app refuses to connect and warns you.
   To accept a verified new identity, use **Forget host key** under **Settings → Machine**, then confirm the new fingerprint.
3. **The machine password is used once.** If you use a password for setup, the app uses it only to add the phone's public key
   to the machine's list of allowed keys, and only after you have confirmed the fingerprint. The password is never saved;
   the app clears its copy as soon as it has been used. After that, the phone signs in with its key.
4. **One encrypted channel.** Everything (the agents list, terminal output, your keystrokes, images you send) travels inside
   that single SSH connection to `hc`, herdr's command line tool, running under your own account on the machine.

The app does not open any port on your phone and does not listen for incoming connections.

## What data goes where

| Data | Where it goes |
|---|---|
| Terminal content, agent states, your keystrokes and commands | Only between your phone and your machine, encrypted by SSH. |
| Images and other files you attach, including marked-up images | Herdr copies them to the selected terminal's machine so the agent can read them. Herdr keeps them until that terminal's record is removed. |
| Dictation with the **device** option (the default) | Processed on the phone. On iPhone the app requires on-device recognition; on Android it uses the on-device recognizer. No audio leaves the phone. |
| Dictation with a **cloud** option (OpenAI, ElevenLabs, Azure, Inworld) | When you stop dictating, the recording is uploaded to that provider with your API key. If the upload fails, the recording stays on the phone until you retry or discard it. |
| Dictation with **your own server** | While you speak, each phrase is sent to the address you entered, with your API key if you saved one, so its text shows as you talk; the phrase being spoken is sent again as it grows. The whole recording is sent only when a phrase got no answer or the speech was too quiet to cut into phrases; if that fails, it stays on the phone until you retry or discard it. The word list (the app's built-in terms and your own words) is sent with each request, and each phrase also carries the last words this dictation already wrote and the two seconds of audio before it. |
| Reading aloud with the **device** voice | Spoken by the phone's own voices. Nothing is sent. |
| Reading aloud with a **cloud** voice (OpenAI, ElevenLabs, Azure, Fish Audio, Inworld) | The text being read is sent to that provider, with your API key. |
| Reading aloud with **your own server** | The text is sent only to the address you entered. |
| API keys for voice and dictation services | Stored in the phone's secure storage. Sent only to their own service. |
| Settings (machine address and user, theme, language, keys you configure) | Stored on the phone (on iPhone they are also part of your own device backups). Never sent to any Remote Shell server. |

When you use a cloud provider, its own privacy policy applies to what you send it.

## Notifications

Notices such as "agent finished" or "agent needs you" are created **on the phone** from what the machine reports. They do not go
through Apple's or Google's push services, so they arrive while the app is open or recently in the background: the app
keeps its connection for up to 15 minutes in the background, and iOS may end it sooner.

## Permissions the app asks for

| Permission | Why |
|---|---|
| Local network (iPhone) | To reach your machine on your Wi-Fi. |
| Microphone, speech recognition | Only while you dictate. |
| Camera | Only when you choose to take a photo to send to an agent. |
| Add to photos (iPhone) | Only when you tap "Save to photos" on an image. |
| Storage (Android 9 only) | Only when you tap "Save to photos" on an image. |
| Notifications | To tell you when an agent finishes or needs you. |
| Background audio | So a reading continues while the screen is off or another app is in front. |
| Battery exemption (Android) | So the connection, and with it agent notices, is not cut while the app is in the background. |

## Good practices on your side

- Limit SSH access to accounts that need it. On macOS, limit Remote Login to your own account.
- If you lose a phone, remove only its public key line from the [authorized keys file for your machine and account](getting-started.md#add-the-phones-key-manually).
  Look for the comment at the end of the line, which starts with `remoteshell@` followed by the phone's name.
- Reach your machine through your home network or a VPN such as [Tailscale](getting-started.md#use-it-away-from-home)
  rather than exposing SSH to the internet. You never need to open a port on your router.

## Reporting a problem

If you find a security issue, please report it privately as described in [SECURITY.md](../SECURITY.md).
