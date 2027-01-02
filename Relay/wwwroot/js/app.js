window.exampleLogin = {
    loginViaFetch: async function (loginData) {
        // Prepare form data
        const formData = new FormData();
        formData.append("Username", loginData.username);
        formData.append("Password", loginData.password);
        formData.append("RememberMe", loginData.rememberMe);

        // Perform a POST to /process-login, including credentials
        // so the server’s Set-Cookie is accepted by the browser
        const response = await fetch("/process-login", {
            method: "POST",
            body: formData,
            credentials: "include" // ensures cookies flow
        });

        if (!response.ok) {
            // e.g. 401 or 500
            return false;
        }

        return true;
    },

    // From the browser, not the server: the address the browser uses (a proxy, an ssh tunnel) may not reach Relay
    // from its own machine.
    registerViaFetch: async function (registration) {
        const response = await fetch("/register", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(registration),
            credentials: "include"
        });
        try {
            return await response.json();
        } catch {
            return { success: false, message: null };
        }
    }
};