# ADR-0032: The UI is built with Angular

**Status:** Accepted · **Date:** 2026-12-31

## Context
Phase 4 adds a small UI (specification §8). It is a tool for the employees of a company, used all day: lists, forms with many fields, and actions that depend on the status of a document and on the permissions of the user. The specification named React with TypeScript as an initial choice, made before the screens were known. No code of the UI exists yet, so the choice can still be changed without a cost.

## Decision
- **Angular (MIT) with TypeScript (Apache 2.0).** Forms, routing and dependency injection are parts of the framework, and this UI needs all three.
- **The components are our own**, without a component library.
- The UI knows mini-erp only over HTTP, through a client generated from the OpenAPI document.

## Alternatives considered
- **React**: the largest choice of libraries and the least fixed structure. Forms and routing would be separate libraries, each to be chosen, checked and kept up to date. It would be the better choice for a UI with few forms and much of its own interaction.
- **Vue**: easy to start with, and its router is an official package. Validation of forms would still be a separate library or our own code.
- **Blazor**: the whole system in C#, with one toolchain. The types of the API could then be shared directly instead of through the OpenAPI document, which would tie the UI to the code of the API.

## Consequences
- The parts that a tool with forms and tables needs come from one source, in versions that fit together.
- Angular brings more structure and more files than these few screens would need by themselves.
- A new major version of Angular comes regularly, and each is supported for a limited time, so the UI needs upgrades also when nothing in it changes.
- Without a component library, the tables, the dialog with search and their use with the keyboard are ours to build and test.
- Building the UI needs Node, which joins the .NET SDK as a tool for development. Whoever only runs the system does not need it: the UI is built in a container (specification §8).
