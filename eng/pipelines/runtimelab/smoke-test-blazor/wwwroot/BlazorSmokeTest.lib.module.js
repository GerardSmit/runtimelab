// A JavaScript initializer: Blazor calls these functions around the start of the application.
export function beforeWebAssemblyStart() {
    window.initializerEvents = ["before"];
}

export function afterWebAssemblyStarted() {
    window.initializerEvents.push("after");
}
