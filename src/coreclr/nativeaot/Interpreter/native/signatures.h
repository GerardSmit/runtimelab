// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

/* Signatures, as types that the translator and the type system use. Include "translate.h" first. */
void sig_init(const Callbacks* callbacks, Type** types, int* error);
/* The type at "*p", which moves past it. */
Type* sig_type(const Context* context, const uint8_t** p);
/* The result and the parameters of a method, or null after an error. */
Type** sig_method(const Context* context, const uint8_t* signature);
/* Whether two tokens of definitions or references are the same type. */
int sig_same(const Context* a, uint32_t x, const Context* b, uint32_t y);
