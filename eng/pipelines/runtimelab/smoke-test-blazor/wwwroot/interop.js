// The JavaScript side of the Interop page.
window.blazorSmoke = {
    add: (a, b) => a + b,
    makeItems: count => Array.from({ length: count }, (_, i) => ({ name: "item", value: i })),
    callStatic: async () => {
        const doubled = await DotNet.invokeMethodAsync("BlazorSmokeTest", "Double", 21);
        const repeated = await DotNet.invokeMethodAsync("BlazorSmokeTest", "Repeat", "ab", 2);
        return `${doubled}/${repeated.join("")}`;
    },
    callInstance: async reference => {
        await reference.invokeMethodAsync("Describe", "x");
        return await reference.invokeMethodAsync("Describe", "x");
    },
};
