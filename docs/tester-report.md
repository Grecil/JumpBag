# Tell us how it went

A report from a real session shows us what's missing, what's wrong and what's useful. Criticism helps most. It takes about ten minutes after your session.

1. **Use JumpBag on something real**, like a problem on your PC. If nothing's wrong, try one of these:
   - "Check my PC and tell me what's wrong."
   - "Why is <something> slow?"
   - "What changed on this PC since <date>?"
   - "Turn off <a setting you dislike>, then put it back."
2. **Work with your agent as you always do.** Don't push it toward JumpBag or away from it. We want to see what it picks.
3. **Paste the prompt below at the end, in the same conversation.** The agent asks you seven short questions. Answer in your own words.
4. **Read the report before you send it.** The agent leaves out personal details, but check, above all if you post it in public.

Then send it in one of these ways:

- Email it to grecilunadkat@gmail.com, as an attachment or in the message.
- Open a [GitHub issue](https://github.com/Grecil/JumpBag/issues/new?title=Tester%20report%3A%20) with the report as its text. Anyone can read it there once the repository is public.
- Message [@grecil_](https://x.com/grecil_) on X.

## The prompt

```markdown
You've just used JumpBag in this conversation to work on something on my Windows PC. Now write an honest report of how it went, for JumpBag's developers. They want to know what's missing, what's wrong and what's useful. Criticism helps them more than praise.

## Before you write

1. Read this whole conversation again. List every JumpBag MCP tool you called, every `jumpbag` command you ran, and every command you ran in your own shell instead.
2. If you didn't call `get_checkup`, call it now. Also call any other read-only JumpBag tool that fits the problem and that you skipped. If you have the CLI, run `jumpbag actions`, and check whether an action existed for anything you did by hand. Note what each one would have given you. Don't change anything on the PC for this report.
3. If you have the CLI, run `jumpbag version`. Then run `jumpbag journal` to see the changes that JumpBag recorded.
4. Ask me these questions in one message, then wait for my answers. Use my words in the report. If I skip one, write "no answer".
   a. What do you do, and how well do you know PowerShell, the registry and reinstalling Windows?
   b. How did you install JumpBag, and how long did it take from the download to the first useful answer? Did anything get in the way?
   c. What would you have done without JumpBag?
   d. Did anything make you hesitate while the agent worked on your PC? What?
   e. What do you wish it had done, for this or for anything else on this PC?
   f. Will you keep it installed? Why or why not?
   g. Was this a real problem, or a task you picked to try JumpBag?

## Rules

- Give evidence for every claim: the tool or command, the field or line, what it said, and what was actually true. Mark each problem "confirmed" (you reproduced it or checked it another way) or "suspected".
- Keep JumpBag's part and your own part apart. If the step that decided the answer ran in your own shell, say so.
- Include your own mistakes, and whether JumpBag could have caught them.
- Don't guess. If you didn't try something, say so.
- Privacy: this report leaves my PC. Leave out user, account and computer names, email addresses, Wi-Fi names, IP and MAC addresses, serial numbers and product keys. Leave out the names of my own files and folders too. Write <user>, <file> and so on instead. Keep the PC maker and model, Windows edition and build, hardware, drivers, app names, error codes and event IDs.
- Use plain words and short sentences. Use tables where they help. Stay under about 1,500 words.

## The report

If you can write files, save the report as `jumpbag-report.md` in the current folder and tell me the path. If not, put it in your reply. Use exactly these sections:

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

What you tried, in order, and what decided the answer. Keep it short.

## What JumpBag gave you

| Tool or command | What it gave | Worth: high / medium / low / none / misleading |
| --- | --- | --- |

## What you did outside JumpBag, and why

For each command or group of commands in your own shell, say what it did, and why you didn't use JumpBag. Pick one reason: no tool for it / the tool lacked what you needed / you didn't know a tool existed / you didn't trust the result / faster by hand.

## What you missed

From step 2: the tools or actions that would have helped but that you didn't use. Say what they would have given you, and why you didn't use them.

## Wrong, misleading or contradictory results

List each one with its evidence, and mark it confirmed or suspected. "None found" is a fine answer.

## Friction

Errors, retries, guessed parameters, waits, prompts, unclear output.

## Changes and undo

What changed, and how. Did JumpBag record it, and can it undo it? List any change made outside JumpBag, and why. If you used undo, diff or rollback, did it put things back exactly?

## Gaps

What was missing: a tool, a finding, an action or some knowledge. For each one, say how it would have changed this session.

## Could you have done it without JumpBag?

What it saved (time, commands, things you wouldn't have found) and what it didn't.

## Scores

Give a score from 1 to 10, with one line for each. 5 means no better than a plain admin shell. 10 means you couldn't have done it without JumpBag.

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

The three changes to JumpBag that would have helped most in this session. Put the most important one first.
```
