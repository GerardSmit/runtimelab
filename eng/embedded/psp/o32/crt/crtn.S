/* End of _init and _fini for o32. */
	.set	noreorder
	.section .init,"ax",@progbits
	lw	$ra, 20($sp)
	jr	$ra
	addiu	$sp, $sp, 32

	.section .fini,"ax",@progbits
	lw	$ra, 20($sp)
	jr	$ra
	addiu	$sp, $sp, 32
