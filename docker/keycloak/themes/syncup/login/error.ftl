<#import "template.ftl" as layout>
<@layout.registrationLayout displayMessage=false; section>
    <#if section = "title">
        ${msg("errorTitle")}
    <#elseif section = "header">
        ${msg("errorTitle")}
    <#elseif section = "form">
        <div class="syncup-form-title syncup-error-title">
            <h2>${msg("errorTitle")}</h2>
            <p>${kcSanitize(message.summary)?no_esc}</p>
        </div>
        <#if client?? && client.baseUrl?has_content>
            <a class="syncup-primary" href="${client.baseUrl}">${kcSanitize(msg("backToApplication"))?no_esc}</a>
        </#if>
    </#if>
</@>
