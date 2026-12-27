# Google Books plugin

`chronicle.plugin.googlebooks`, repository `Chronicle.Plugin.GoogleBooks`. Book and audiobook descriptions, covers, ratings,
ISBNs, publisher and categories. Design and run record: [`../plans/2026-12-26-google-books-plugin-design.md`](../plans/2026-12-26-google-books-plugin-design.md).

## Setup

1. console.cloud.google.com, APIs & Services: enable the **Books API**, then Credentials, Create credentials, **API key**.
2. In Chronicle, Plugins, Google Books: paste the key, choose the language of your books, Save, then Test.
3. Settings, Metadata Assignment: add Google Books to the fields of Books and Audiobooks. It defaults to after Hardcover and
   Open Library.

## What it does

* Looks up books only (under an author or a series). Google has no author or series records.
* Takes a match on its own only when the title is equal and the author matches. Everything else is offered in Fix Match.
* Picks the edition in your language with the most data and keeps every matching edition's record.
* Fix Match accepts a volume id, `googlebooks:` + id, a books.google address or an ISBN.

## Limits

* About 1,000 requests a day on a free key, two or so per book. When the day's quota is used up the plugin pauses until
  midnight Pacific time.
* After correcting a refused key, reset the plugin's Authentication Failed items on the Enrichment page.
* Editions other than the chosen one keep only what Google's search returns.

## Terms

The Google APIs terms forbid building databases or permanent copies of API results beyond the cache header; Chronicle stores
what it fetches. Google may revoke a key. Google asks for "Powered by Google" attribution and a link to each book's page.
