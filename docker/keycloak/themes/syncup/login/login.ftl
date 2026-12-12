<#import "template.ftl" as layout>
<@layout.registrationLayout displayInfo=realm.registrationAllowed && !registrationDisabled?? displayMessage=!messagesPerField.existsError('username','password'); section>
    <#if section = "title">
        ${msg("loginTitle")}
    <#elseif section = "header">
        ${msg("loginAccountTitle")}
    <#elseif section = "form">
        <div class="syncup-form-title">
            <h2>${msg("loginAccountTitle")}</h2>
            <p>Sign in to enter the backstage pass.</p>
        </div>

        <#if social.providers??>
            <div class="syncup-social" aria-label="${msg("identity-provider-login-label")}">
                <#list social.providers as p>
                    <a class="syncup-primary" id="social-${p.alias}" href="${p.loginUrl}">
                        <span>${p.displayName}</span>
                    </a>
                </#list>
            </div>
        </#if>

        <#if realm.password>
            <#if social.providers?? && social.providers?size gt 0>
                <div class="syncup-divider"><span>or</span></div>
            </#if>
            <form id="kc-form-login" onsubmit="login.disabled = true; return true;" action="${url.loginAction}" method="post">
                <div class="syncup-field">
                    <label for="username"><#if !realm.loginWithEmailAllowed>${msg("username")}<#elseif !realm.registrationEmailAsUsername>${msg("usernameOrEmail")}<#else>${msg("email")}</#if></label>
                    <input id="username" name="username" value="${(login.username!'')}" type="text" autofocus autocomplete="username" required>
                </div>

                <#if realm.resetPasswordAllowed>
                    <div class="syncup-reset">
                        <a href="${url.loginResetCredentialsUrl}">${msg("doForgotPassword")}</a>
                    </div>
                </#if>

                <div class="syncup-field">
                    <label for="password">${msg("password")}</label>
                    <input id="password" name="password" type="password" autocomplete="current-password" required>
                </div>

                <#if realm.rememberMe && !usernameHidden??>
                    <label class="syncup-remember" for="rememberMe">
                        <input id="rememberMe" name="rememberMe" type="checkbox" <#if login.rememberMe??>checked</#if>>
                        ${msg("rememberMe")}
                    </label>
                </#if>

                <button id="kc-login" class="syncup-primary" name="login" type="submit">${msg("doLogIn")}</button>
            </form>
        </#if>
    </#if>
</@>
