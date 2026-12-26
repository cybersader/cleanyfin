---
title: Edge finder
description: How Cleanyfin suggests where a marked scene starts and ends, and which models may look at it.
---

The review page calls this **Find the scene**. A press on the remote saves one moment. Someone still has to find where the scene starts and ends. The edge finder suggests both, and a person approves or adjusts them.

## What it does

1. A reviewer opens a saved press on the review page and selects **Find the scene**.
2. The Jellyfin server decodes a short stretch of the movie around the press and lists the camera cuts. This step uses no AI.
3. If a picture model is set up, the server shows it one still from each shot and asks whether the shot contains the tagged content.
4. The page moves the start and end handles, on camera cuts where it found them. Nothing is saved until the reviewer approves the scene, and nothing filters until the approved scenes are turned on.

The review page also looks up camera cuts on its own when a scene opens, so its handles can snap to them. That lookup never uses a model and gives way as soon as **Find the scene** is pressed.

With no model set up, the finder offers only the camera cuts around the press and says so. It never presents a single shot as the whole scene.

## Limits

- The first search covers 60 seconds before the press and 60 seconds after. If matching shots reach the edge of the search, it widens once, to at most 5 minutes in total. If they still reach the edge, the result says the scene may continue.
- Stills are at most 512 pixels on the long side. They stay in memory and are never written to disk, logged, or sent to a Hub.
- One search runs at a time, with a time limit and a limit on the number of stills.
- The media file is only read.

## Models

The server calls any address that speaks the OpenAI-compatible chat API. That covers local programs such as Ollama, llama.cpp and LM Studio, and outside providers used with your own key.

An administrator sets the address, model name and optional key under **Settings** in `/cleanyfin/tools`. The key is stored on the server in a file only Jellyfin can read, and is never shown again or returned by any API. It is tied to the scheme, host and port it was entered for, and saving a different one deletes it.

## What may leave the house

An address counts as **at home** only when every IP address it resolves to is loopback, private, link-local or in the shared range Tailscale uses. The connection is made to the address that was checked, and redirects are refused.

Any other address is **outside**. An administrator chooses one rule for pictures:

| Rule | Effect |
| --- | --- |
| **Never** (default) | The server refuses to send. |
| **Ask each time** | The review page shows how many stills would go to which host, and the reviewer confirms that search. |
| **Always** | Sends without asking. |

The server enforces the rule, not the page. A key is never sent over plain HTTP to an outside address. Each outside search adds an entry with the host and the number of stills to a separate edge-finder audit log, so older versions of Cleanyfin can still open the household's marks.

Agreeing to a search names the host, and the server refuses if the address has changed since. The server checks the settings again before every still, so changing the address, model, key or rule stops a running search. If a search fails, the page says how many stills had already gone out.

Sound and subtitle text will get their own address, model and rule when those searches are built. Turning one on never turns on another.

## Suggested bounds

- The scene is found from the shot at the press, or the nearest matching shot in the 15 seconds before it, because people press late.
- It grows in both directions while shots match. A gap of up to 4 seconds between matching shots is kept inside the scene, so a brief cutaway doesn't split it.
- A shot longer than 10 seconds is checked in pieces of about 5 seconds, because it may hide a fade or a cut the detector missed. If the scene ends inside it, that end is an estimate and the result says so. Two pieces in a row without a match end the scene.
- If the model refuses or can't judge a shot next to the scene, the shot is included, the search carries on past it, and the result says so. Models are most likely to refuse the most explicit stills.
- If no shot matches, the finder says it found nothing. It does not guess.
