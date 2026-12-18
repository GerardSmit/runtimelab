define void @mix(ptr nonnull %left, ptr nonnull %right, ptr nonnull %output) {
  %frame = alloca i32, align 4
  %end = getelementptr i32, ptr %frame, i32 1
  store ptr %end, ptr @RhpShadowStackLimit
  call fastcc void @Coprocessor_Coprocessor__Mix(ptr %frame, ptr %left, ptr %right, ptr %output)
  ret void
}
@RhpShadowStackLimit = thread_local global ptr null
declare fastcc void @Coprocessor_Coprocessor__Mix(ptr, ptr, ptr, ptr)
