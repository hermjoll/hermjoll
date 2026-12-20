# Default Layout

When a new gallery is created, it should contain the following compartments in the following configuration:

- Left column
  - a half-height System compartment on the top
  - a half-height Directory on the bottom
- Middle column: a full-height Documentation compartment
- Right column: a full-height Contacts compartment

## System

The "System" compartment should contain the following tabs:

### Personas

The Personas tab should show the gallery's active personas, along with select buttons to refine the view.
The user can drag a Persona from the Directory to add, if the user enters the correct password.

### Network

Should show info about the network status.

### Machine

Should show info about the current machine.

## Directory

This shows tabs for Personas, Domains, and Documents (is there a better term?), each of which shows a sortable, searchable list of objects.

Dragging a Persona to an empty spot in the gallery grid creates a new Contacts, pre-filtered to just that contact.

In the Domains tab, you should be able to create a new Domain.

In Documents, you can create a new hypertext mesh, which you can then drag to the gallery.

## Documentation

This is a hypertext mesh with documentation about the system.
The base page should contain an overview, and there should be links (opening in new tabs by default) to both technical aspects of the system,
as well as how the default compartments work.

## Contacts

The top half of Contacts should contain a sortable, searchable list of contacts. User-defined tags should be one of the searchable metadata columns.
The bottom half shows a tree of messages to or from the currently-visible set of contacts.

Dragging a contact from the Directory to Contacts tries to find a common Persona to perform an introduction, if not found, the system won't let you add them to contacts -- displays a message about not being properly introduced.

## Annotations

- Every object in the Directory (Persona card, Domain card, Document card) should have an icon/button to open an Annotation window where you can write notes about it. The control should indicate whether or not there is an existing annotation.
- Every paragraph in a hypertext mesh document should have an annotations button as well.
- Every message in Contacts should also have an annotations button where you can write private notes.
