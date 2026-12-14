# Let designers choose a model using the credentials they have

Workplaces often issue a single provider key, and designers may have no authority to obtain another. Rook offers models and operations supported by the configured credentials, respects saved provider preferences, and shows which provider handles the request. Advanced users retain explicit provider controls.

## Provider selection

Among configured providers that support the requested model, operation, and settings, use the following order.

1. The provider selected for this request.
2. The designer's saved provider preference, editable in settings.
3. Google AI Studio.
4. fal.
5. Vertex AI.

With a single usable provider, proceed without asking for another key. Expose each provider's supported controls. A fallback must preserve the requested settings, including options such as transparency. If no provider can honor them, explain the limitation.

## Interrupted submissions

Automatic fallback is allowed only when Rook can establish that the first provider never accepted the job. If acceptance is uncertain, try to recover the original job and report its status. This avoids charging twice for a single action.

## Saved work

Resolve a retired preview to a verified equivalent production endpoint automatically. If the same model is available through another provider, apply the fallback rules above. A different model can change the result, so recommend the replacement and wait for the designer to choose it. Preserve existing outputs and never start a paid generation just because a definition was opened.
