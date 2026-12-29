# ADR 002: Product name

- **Date:** 29 December 2026
- **Status:** Accepted
- **PRD references:** sections 15 and 18

## Decision

The product is called **Islewatch**. The solution, projects, namespaces, executable and data folder all use it.

Code keeps the word "Island" where it means the notch on screen, for example `IslandWindow` and `IslandState`. That is the spec's word for the interface element, not the product.

## Why this name

- It says what the app does: an *isle* that *watches*. Said aloud it is "I'll watch", which answers the lead feature, Watch this.
- Nobody else in this category uses it. Island and notch apps are crowded, and most short words about islands, windows or roofs are taken.
- It does not use "Dynamic Island", which section 15 of the spec rules out.

## What was checked

| Place | Result on 29 December 2026 |
|---|---|
| GitHub repositories | None with this name |
| App Store for iPhone and Mac | No app |
| Microsoft Store and winget | No app |
| NuGet and npm | Name free |
| GitHub organisation, `islewatch.app`, `islewatch.dev` | Free |
| Web search | No software. A US estate agent offers a home-inspection service called "Isle Watch It" |

This was not a legal trademark search. Do one before a Store release.

## Names ruled out

| Name | Why |
|---|---|
| Islet | Island apps with this name exist on Windows and on Mac |
| Oriel | A Windows notch app, and a browser in the Microsoft Store |
| Skerry | A Windows island app in the Microsoft Store |
| Dormer, Insula | Mac notch apps. Insula is also an AI product, and a US company holds software-class trademarks under that name |
| Bobber | A Mac desktop companion |
| Keeplet | An iPhone productivity app |
| Hushbell | A desktop voice assistant |
| Atoll, Perch, Pillar, Crest, Isle, Nusa | Island or notch apps |

The runner-up was **Heedlet**. It is just as unused, but it reads like "heedless", the opposite of what the app does.

## Known weak points

- Two other Windows island apps start with the same word: IsleBar and Isle Notch.
- Seen without context, "watch" can suggest a wristwatch. Use the name together with the line "keeps track of your work, so you don't have to".
- The silent *s* means some people will spell it wrong after only hearing it.
