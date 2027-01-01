/* The layout of a Windows CE program (see pe-header.S). Windows CE loads every program at 0x10000. */
ENTRY(wince_start)
__pe_image_base = 0x10000;
PROVIDE(__pe_stack_reserve = 0x100000);

SECTIONS
{
  . = __pe_image_base;
  .pe : { KEEP(*(.pe.header)) }
  __pe_headers_size = ALIGN(0x1000) - __pe_image_base;

  . = ALIGN(0x1000);
  __pe_text = .;
  .text : { *(.text.wince_start) *(.text .text.*) *(.glue_7 .glue_7t) *(.vfp11_veneer .v4_bx) }
  .rodata : ALIGN(8) { *(.rodata .rodata.*) *(.gcc_except_table .gcc_except_table.*) }
  .ARM.extab : { *(.ARM.extab .ARM.extab.*) }
  __exidx_start = .;
  .ARM.exidx : { *(.ARM.exidx .ARM.exidx.*) }
  __exidx_end = .;
  .tdata : ALIGN(8) { __tdata_start = .; *(.tdata .tdata.*) __tdata_end = .; }
  .tbss : ALIGN(8) { *(.tbss .tbss.*) *(.tcommon) }
  __tls_size = ALIGN(SIZEOF(.tdata), ALIGNOF(.tbss)) + SIZEOF(.tbss);
  __tls_align = MAX(ALIGNOF(.tdata), ALIGNOF(.tbss));
  .text.end : { . = ALIGN(0x1000); }

  __pe_data = .;
  .data : { *(.data .data.*) *(.got .got.plt) }
  .preinit_array : { __preinit_array_start = .; KEEP(*(.preinit_array)) __preinit_array_end = .; }
  .init_array : { __init_array_start = .; KEEP(*(SORT_BY_INIT_PRIORITY(.init_array.*))) KEEP(*(.init_array)) __init_array_end = .; }
  .fini_array : { __fini_array_start = .; KEEP(*(.fini_array.*)) KEEP(*(.fini_array)) __fini_array_end = .; }
  /* The tables that ILC bounds with __start and __stop symbols. */
  __modules : { __start___modules = .; KEEP(*(__modules)) __stop___modules = .; }
  .idata : ALIGN(4)
  {
    __pe_imports = .;
    KEEP(*(.idata.directory))
    __pe_imports_end = .;
    __pe_ilt = .; KEEP(*(.idata.ilt))
    __pe_iat = .; KEEP(*(.idata.iat))
    KEEP(*(.idata.names))
    . = ALIGN(0x1000);
  }
  __pe_data_file_end = .;
  .bss (NOLOAD) : ALIGN(8) { __bss_start = .; *(.bss .bss.*) *(COMMON) . = ALIGN(8); __bss_end = .; }
  . = ALIGN(0x1000);
  __pe_end = .;

  __pe_text_rva = __pe_text - __pe_image_base;
  __pe_text_size = __pe_data - __pe_text;
  __pe_data_rva = __pe_data - __pe_image_base;
  __pe_data_file_size = __pe_data_file_end - __pe_data;
  __pe_data_size = __pe_end - __pe_data;
  __pe_bss_size = __pe_end - __pe_data_file_end;
  __pe_image_size = __pe_end - __pe_image_base;
  __pe_entry_rva = wince_start - __pe_image_base;
  __pe_imports_rva = __pe_imports - __pe_image_base;
  __pe_imports_size = __pe_imports_end - __pe_imports;
  __pe_ilt_rva = __pe_ilt - __pe_image_base;
  __pe_iat_rva = __pe_iat - __pe_image_base;
  __pe_dll_name_rva = __pe_dll_name - __pe_image_base;

  .comment 0 : { *(.comment) }
  .ARM.attributes 0 : { *(.ARM.attributes) }
  .symtab 0 : { *(.symtab) }
  .strtab 0 : { *(.strtab) }
  .shstrtab 0 : { *(.shstrtab) }
  /DISCARD/ : { *(.note.*) }
}
