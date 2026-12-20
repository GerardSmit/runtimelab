// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Linked into browser applications that are not started through the JS runtime ("DotNetJsApi"), which has its own
// version of this function ("globalization-locale.ts" of System.Native.Browser). CultureData.Browser.cs calls it for
// the English and native names of a culture, which the ICU data of the browser does not contain.
addToLibrary({
    // Writes "<language>##<region>" (or "<language>" for a neutral culture) for the locale, named in the language of
    // the culture, into the buffer. Returns null, or an error message allocated with "malloc" that the caller frees.
    SystemJS_GetLocaleInfo__deps: ['$UTF16ToString', '$stringToUTF16', 'malloc'],
    SystemJS_GetLocaleInfo: (culture, cultureLength, locale, localeLength, dst, dstMaxLength, dstLength) => {
        const writeResult = (value) => {
            if (value.length > dstMaxLength) {
                throw new Error(`Locale info for locale=${localeNameOriginal} exceeds length of ${dstMaxLength}.`);
            }
            for (let i = 0; i < value.length; i++) {
                HEAPU16[(dst >> 1) + i] = value.charCodeAt(i);
            }
            HEAP32[dstLength >> 2] = value.length;
            return 0;
        };

        const normalizeLocale = (name) => {
            if (!name) return undefined;
            try {
                name = name.toLocaleLowerCase().replace("_", "-");
                if (name.startsWith("zh-")) {
                    // Browsers do not take "zh-chs" and "zh-cht" for "zh-Hans" and "zh-Hant".
                    name = name.replace("-chs", "-Hans").replace("-cht", "-Hant");
                }
                const canonicalLocales = Intl.getCanonicalLocales(name);
                return canonicalLocales.length > 0 ? canonicalLocales[0] : undefined;
            } catch {
                return undefined;
            }
        };

        let localeNameOriginal;
        try {
            localeNameOriginal = UTF16ToString(locale, 2 * localeLength, true);
            const localeName = normalizeLocale(localeNameOriginal);
            if (!localeName && localeNameOriginal) {
                // A non-standard or malformed locale is passed through.
                return writeResult(localeNameOriginal);
            }
            const cultureName = normalizeLocale(UTF16ToString(culture, 2 * cultureLength, true));
            if (!localeName || !cultureName) {
                throw new Error(`Locale or culture name is null or empty. localeName=${localeName}, cultureName=${cultureName}`);
            }

            // The locale is "language", "language-region", "language-script-region" or "language-script"; the
            // last one makes the region lookup throw a RangeError.
            const localeParts = localeName.split("-");
            let languageName, regionName;
            try {
                const region = localeParts.length > 1 ? localeParts.pop() : undefined;
                regionName = region ? new Intl.DisplayNames([cultureName], { type: "region" }).of(region) : undefined;
                languageName = new Intl.DisplayNames([cultureName], { type: "language" }).of(localeParts.join("-"));
            } catch (error) {
                if (!(error instanceof RangeError)) throw error;
                try {
                    languageName = new Intl.DisplayNames([cultureName], { type: "language" }).of(localeName);
                } catch (innerError) {
                    if (innerError instanceof RangeError && localeNameOriginal) {
                        // A malformed locale such as "xx-u-xx" is passed through.
                        return writeResult(localeNameOriginal);
                    }
                    throw innerError;
                }
            }

            const result = [languageName, regionName].join("##");
            if (!result) {
                throw new Error(`Locale info for locale=${localeName} is null or empty.`);
            }
            return writeResult(result);
        } catch (ex) {
            HEAP32[dstLength >> 2] = -1;
            const message = String(ex);
            const size = 2 * (message.length + 1);
            const buffer = _malloc(size);
            stringToUTF16(message, buffer, size);
            return buffer;
        }
    },
});
