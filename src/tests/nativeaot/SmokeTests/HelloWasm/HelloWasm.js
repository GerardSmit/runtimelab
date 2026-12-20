globalThis.Answer = function () { return 42; }

// Whether the "Intl" API of the host has the names of languages. Without that data (the Chrome of the CI, for one),
// "Intl.DisplayNames" gives the codes back.
globalThis.HasIntlDisplayNames = function () { return new Intl.DisplayNames(["en-US"], { type: "language" }).of("fr") === "French" ? 1 : 0; }
