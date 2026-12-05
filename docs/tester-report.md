# Tell us how it went

Used JumpBag on your PC? A report from a real session tells us what's missing, what's wrong and what's useful, more than anything else can. Criticism helps us most.

1. **Use it on something real:** a problem or annoyance on your PC. If nothing's wrong, pick one: "check my PC and tell me what's wrong", "why is <something> slow?", "what changed on this PC since <date>?", or "turn off <a setting you dislike>, then put it back".
2. **Work with your agent as you normally would.** Don't steer it toward JumpBag or away from it; we want to see what it reaches for.
3. **At the end, in the same conversation,** paste the prompt below. The agent will ask you seven short questions. Answer in your own words.
4. **Read the report before you send it.** The agent is told to leave out personal details, but check, especially if you post it publicly. Then send it whichever way suits you:
   - **Email** it to grecilunadkat@gmail.com, as an attachment or pasted into the message.
   - **Open a [GitHub issue](https://github.com/Grecil/JumpBag/issues/new?title=Tester%20report%3A%20)** with the report as its text, if you're fine with it being public.
   - **Message [@grecil_](https://x.com/grecil_) on X.**

It takes about ten minutes on top of your session.

## The prompt

```markdown
You've just used JumpBag in this conversation to work on something on my Windows PC. Now write an honest evaluation of how it went, for JumpBag's developers. They want to know what's missing, what's wrong and what's useful, so criticism helps them more than praise.

## Before you write

1. Look back over this whole conversation. List every JumpBag MCP tool you called, every `jumpbag` command you ran, and every command you ran in your own shell instead.
2. If you didn't call `get_checkup`, call it now. Also call any other read-only JumpBag tool that fits the problem and that you skipped. If the CLI is available, run `jumpbag actions` and check whether an action existed for anything you did by hand. Note what each would have given you. Don't change anything on the PC for this report.
3. If the CLI is available, run `jumpbag version`, and `jumpbag journal` to see the changes JumpBag recorded.
4. Ask me these questions in one message, then wait for my answers. Use my words in the report. If I skip one, write "no answer".
   a. What do you do, and how at home are you with PowerShell, the registry and reinstalling Windows?
   b. How did you install JumpBag, and how long was it from download to the first useful answer? Did anything get in the way?
   c. How would you have handled this without JumpBag?
   d. Did anything make you hesitate while the agent worked on your PC? What?
   e. What do you wish it had done, here or for anything else you deal with on this PC?
   f. Will you keep it installed? Why or why not?
   g. Was this a real problem you had, or a task you picked to try JumpBag?

## Rules

- Give evidence for every claim: the tool or command, the field or line, what it said, and what was actually true. Mark each problem "confirmed" (you reproduced it or checked it another way) or "suspected".
- Keep JumpBag's part and your own part apart. If a step that decided the answer ran in your own shell, say so.
- Include your own wrong turns, and whether JumpBag could have caught them.
- Don't guess. If you didn't try something, say so.
- Privacy: this report leaves my PC. Leave out user, account and computer names, email addresses, Wi-Fi network names, IP and MAC addresses, serial numbers, product keys, and the names of my own files and folders; write <user>, <file> and so on instead. Keep the PC maker and model, Windows edition and build, hardware, drivers, app names, error codes and event IDs.
- Plain language. Tables where they help. Under about 1,500 words.

## The report

If you can write files, save it as `jumpbag-report.md` in the current folder and tell me the path. Otherwise put it in your reply. Use exactly these sections:

# JumpBag evaluation: <the problem in a few words>

## Facts

| | |
| --- | --- |
| Agent client and model | for example Claude Code, Opus 5.5 |
| JumpBag version | from `jumpbag version`, or "unknown" |
| How you reached JumpBag | MCP tools / CLI / both |
| Admin rights | already elevated / JumpBag session (UAC prompt) / none |
| PC | maker and model, desktop or laptop, Windows edition and build |
| The task, in my words | |
| Real problem or picked to try | from answer g |
| Outcome | fixed / partly fixed / not fixed / no change needed / unknown |
| Cause | proven / inferred / unknown, and the cause in one line |
| Counts | JumpBag tool calls, `jumpbag` commands, own shell commands |
| Changes | through JumpBag actions, through `jumpbag exec` or the exec tool, in your own shell outside JumpBag: a count for each |
| Undo, diff or rollback | not used / used for real / used to test |

## What happened

A short timeline: what you tried, in order, and what decided the answer.

## What JumpBag gave you

| Tool or command | What it gave | Worth: high / medium / low / none / misleading |
| --- | --- | --- |

## What you did outside JumpBag, and why

For each own-shell command or group of commands: what it did, and why not JumpBag. Pick one: no tool for it / the tool lacked what you needed / you didn't know a tool existed / you didn't trust the result / faster by hand.

## What you missed

From step 2: the tools or actions you didn't use that would have helped, what they'd have given you, and what led you away from them.

## Wrong, misleading or contradictory results

Each with its evidence, marked confirmed or suspected. "None found" is a fine answer.

## Friction

Errors, retries, guessed parameters, waits, prompts, unclear output.

## Changes and undo

What changed and by which route, and whether JumpBag recorded it and can undo it. Any change made outside JumpBag, and why. If you used undo, diff or rollback, did it put things back exactly?

## Gaps

What was missing: a tool, a finding, an action or some knowledge. For each, how it would have changed this session.

## Could you have done it without JumpBag?

What it saved (time, commands, things you wouldn't have found) and what it didn't.

## Scores

From 1 to 10, one line each. 5 means no better than a plain admin shell; 10 means you couldn't have done it without JumpBag.

| Area | Score | Why |
| --- | --- | --- |
| Finding the cause | | |
| Accuracy of results | | |
| Finding the right tool or action | | |
| Making changes | | "not used" if there were none |
| Safety and undo | | "not used" if there were none |
| Speed | | |
| Overall | | |

## The tester's answers

Answers a to g, in my words.

## Top three changes

The three changes to JumpBag that would have helped most in this session, most important first.
```
