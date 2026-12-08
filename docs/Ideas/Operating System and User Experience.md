# Goals

The system should appear as a global single-system image. However, access to parts of the system may be partitioned by organizational capability.

## Identity

There are several identity-related "things": there's a single persona (of which an actual human may have many). Then there is a hierarchy of organizational buckets, e.g. a company with internal divisions. Personas are "owned" by the parent organization, but may be associated with any number of the internal divisions. A persona may be associated with multiple organizations, but owned by only one.

For example, I, Gordon Tisher, have my own personal identity space/organization. Under that I have one or more personas owned by me. The company I work for has made a persona for me, associated with the corporate division. One or more of my personal personas may also be associated with the "Tisher Household" organization (what's a better word for that?), associated with which my wife and kids also have personas. (The kids's personas were first created and owned by the Tisher Household, but later they were moved to their own personal organization).

Questions:

- What is better terminology than "organization", "persona", etc.?

## 3D & 2D Graphics

Do we provide a low-level system for generating and rendering triangles, plus a 3D scene graph system?

What 2D primitives do we need? At the very least, overlapping window regions.

What about typefaces? I think TrueType is vastly over-complicated. Is there an existing system that can render Unicode grapheme clusters but is without legacy cruft?

## Workspace

The main interface is the "Workspace". A workspace is orthogonal to identity; it's a place to organize "objects" (in the sense of the OS/2 Workplace Shell), that one or more personas / organizations may have read or write access to.

If the user is wearing an AR display, they can see the real world, and objects may be tagged with virtual labels, tracked relative to the world. Then there is the "desktop" layer, which is pinned in one orientation in the world (aligned upright to the local vertical and to a consistent starting azimuth). It is a 180-degree half-cylinder where objects' viewers are pinned. The user looks around to see different parts of the desktop.  There's a pointer moved either by the user's eye-line, or preferably with a pointing finger.

On a computer screen or smaller device, the screen is a view onto that desktop, but the view is moved by swiping or mouse movements or something suitable.

One main desktop object is a persona picker, where you can pick the current persona for purposes of using the system.

Questions:

- What is a better term than "desktop"?

## Desktop Objects

Desktop objects are live viewers for compartments. Some examples: a little window that shows the date and time. For every object, you should be able to pop up a "log" pane (which pops up a (larger, if necessary) window on top of the original one), as well as a "code" pane, which will be a code editor a la SmallTalk or Unison that allows you to modify the object's code -- with a source control system so that you can revert or merge changes from other people, etc. And a "notes" pane -- perhaps this should appear _beside_ the main object window? -- that allows you to annotate any object in the system (as well as real-world objects in the AR view). An app window should also indicate which persona is using it.

Whenever an app shows a list of things -- e.g. a music player, or a document organizer, it should be possible to search and order and filter the things on whatever common metadata the things have, a la the BeOS file system.

Things don't need to be "saved". Orthogonal persistence and versioning should be pervasive, which gets us Undo for free.

## Clipboard

There should be a multi-item clipboard, searchable and easily pastable from.

## Initial Apps: Communication

There should be a "Journal" app, with various "Channels". If you choose, you can publish a persona's channel to the entire world, or to an organization's level, or to a group of other personas only. Personas in whichever category automatically can read what's in the journal (or search, order, and filter entries). However, their annotations remain invisible unless you give permission for them to comment, via a message.

You cannot message someone unless you have been properly introduced. This may be an automatic setting (e.g. your corporation may allow anyone to message anyone else). But in the global scope, you'll need to try to find a common connection and request an "introduction" in order to communicate with them, or in order for your annotations on their public journal entries to be visible to them.

Entries and annotations should be displayed using a threaded approach, a la the Netscape Navigator 3 threaded mail and news reader, which I consider the acme of communication system design :-)

"Email" in this system is simply a private channel where you write a journal entry, then invite someone to annotate it; by default then you are allowed to annotate back, etc. etc.

You can attach a link/capability to any object (for which you have the appropriate "linkability" capability), and thus share things.

## Composition

The editor for documents (bits of code, journal entries) should present as WYSIWYG, but if you hold down Alt or something (how does this work in AR or on a phone?) you should easily be able to see the semantic structure of your document, e.g. bounding boxes for headers and paragraphs, style information. However, this must be an overlay; toggling this mode must NOT move any text on the screen.

There's no such thing as a "web" or "web site"; a domain can publish a hypertext mesh of objects that consist of various single-item journals.

## Directory

There should be a directory of useful apps/objects that one can publish to; filterable by organization, up to the global level.

## UX Principles

- Compartment "objects" in the viewspace should not be allowed to overlap. Menus and other elements inside a compartment may briefly overlap.
- Compartment objects should have a dedicated bottom or side bar that slides open for notifications.
- No keyboard focus stealing! If I'm typing in one window, another's creation or notification should alert somehow but NOT steal my focus.
- Flat design is an anti-pattern; buttons should look like buttons.
- Disable input while changing layouts, so if I click on a button that's about to move, nothing happens.
- Any list of things _must_ be searchable, sortable, and filterable on the things' metadata.
