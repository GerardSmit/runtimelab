/* Start of _init and _fini for o32. The bodies come from crtbegin.o and crtend.o. */
	.set	noreorder
	.section .init,"ax",@progbits
	.globl	_init
	.type	_init, @function
_init:
	addiu	$sp, $sp, -32
	sw	$ra, 20($sp)

	.section .fini,"ax",@progbits
	.globl	_fini
	.type	_fini, @function
_fini:
	addiu	$sp, $sp, -32
	sw	$ra, 20($sp)
