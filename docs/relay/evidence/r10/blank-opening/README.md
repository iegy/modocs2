# R10 blank-document opening

The owner's [Windows 10 workstation report](https://github.com/iegy/modocs/issues/5#issuecomment-7432527584) described slow opening and creation of empty documents, especially spreadsheets and presentations. DOCX felt relatively responsive. The owner tried product `7f7857a` and reported the functions they exercised working. The report does not enumerate individual successful cases or provide timings.

## Windows Server baseline

The [Windows baseline job](https://github.com/iegy/modocs/actions/runs/47484166948/job/145561908383) used the reviewed Portable ZIP with SHA-256 `cc6a71849617b71ab712a043e0ef296caf847f6f5e79ee7317b09e99309ec9c0`. The runner was Windows Server 2025 build 26100 with 2 AMD EPYC 7763 cores, 4 logical processors and 16 GiB RAM. MoDocs ran in Arabic with both Standard and Low memory policies. [Raw Standard samples](before-standard.csv) · [Raw Low samples](before-low.csv) · [Original artifact](https://github.com/iegy/modocs/actions/runs/47484166948/artifacts/15917443842)

Each condition has three fresh app processes. Each process opens the same case twice, closing the first tab between opens. The probe starts its clock at the shell create/open command after file and format choice. The first edit is a key in Writer, a committed cell value in Calc or a new slide in Impress. For keyboard focus it uses a pointer hit-test in the embedded editor. Saving, closing and checking the source bytes happen outside the edit timing. OS file cache was left in its normal state.

Each cell is the median in milliseconds for shell open / first edit.

| Mode and scenario | DOCX first | DOCX next | XLSX first | XLSX next | PPTX first | PPTX next |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard, new | 4479 / 4547 | 193 / 253 | 4377 / 4718 | 162 / 242 | 4606 / 4801 | 187 / 347 |
| Standard, saved blank | 5123 / 5203 | 417 / 481 | 4421 / 4738 | 214 / 302 | 4595 / 4788 | 210 / 369 |
| Low, new | 4629 / 4696 | 190 / 245 | 4269 / 4598 | 160 / 234 | 4439 / 4641 | 181 / 358 |
| Low, saved blank | 4977 / 5041 | 418 / 490 | 4371 / 4694 | 239 / 316 | 4443 / 4643 | 211 / 373 |

The Office lease and UNO connection took median 3.21–3.52 s on the first open. Native model creation/loading and preparation took 0.42–1.04 s. Protected snapshot and preflight cost at most 6 ms at the median for these blank samples. The largest first-open cost was engine startup. Saved blank DOCX spent longer in native model load and preparation than saved XLSX or PPTX on this runner. The DOCX, XLSX and PPTX first edits used different native actions. The Windows Server results describe this benchmark and cannot establish the workstation's timings or ordering.

The candidate starts its private Office process while the editing controller imports its modules, and removes the second workspace refresh at initial tab selection. Captions, consumer security settings and source protection use the existing opening path. Candidate measurements include separate peer creation, native load, model preparation, activation and first usable edit.


## Paired results for product `7a43e33`

Both Windows Server 2025 build 26100 runners reported an AMD EPYC 9V45, 2 cores, 4 logical processors and 16 GiB RAM. Each runner alternated the exact reviewed and candidate Portable ZIPs. The candidate Portable SHA-256 was `14835a54982b1453f9873be165432fd57cc50d30d290fb3c6fd33bc705e3dbf7`. Each run recorded 72 opening and first-edit samples per version. All 288 samples had a first native edit on the initial attempt and passed the save, close and original-bytes checks. Each cell shows the median open / first edit in milliseconds before → after within one runner.

### First runner

| Memory and operation | DOCX first | DOCX next | XLSX first | XLSX next | PPTX first | PPTX next |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard, new | 3642 / 3720 → 3682 / 3741 | 122 / 184 → 129 / 192 | 3612 / 3850 → 3370 / 3640 | 116 / 196 → 116 / 198 | 3677 / 3813 → 3545 / 3663 | 123 / 229 → 128 / 254 |
| Standard, saved | 4025 / 4080 → 3943 / 4002 | 284 / 333 → 280 / 331 | 3586 / 3821 → 3438 / 3863 | 155 / 234 → 156 / 231 | 3448 / 3583 → 3295 / 3443 | 144 / 282 → 142 / 247 |
| Low, new | 3725 / 3800 → 3396 / 3452 | 129 / 182 → 119 / 192 | 3342 / 3599 → 4805 / 5053 | 113 / 189 → 114 / 191 | 3918 / 4065 → 3869 / 3999 | 126 / 265 → 132 / 238 |
| Low, saved | 3734 / 3800 → 4059 / 4123 | 274 / 339 → 277 / 348 | 3489 / 3724 → 3360 / 3596 | 160 / 235 → 165 / 236 | 3830 / 3957 → 3585 / 3728 | 151 / 277 → 151 / 272 |

[Raw samples and environment](paired-7a43e33) · [Original comparison job](https://github.com/iegy/modocs/actions/runs/47484729890/job/145565148794)

### Repeat on an independent runner

| Memory and operation | DOCX first | DOCX next | XLSX first | XLSX next | PPTX first | PPTX next |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard, new | 2635 / 2697 → 2492 / 2549 | 115 / 183 → 114 / 177 | 2496 / 2734 → 2322 / 2545 | 108 / 186 → 111 / 192 | 2783 / 2902 → 2561 / 2687 | 106 / 217 → 107 / 216 |
| Standard, saved | 3071 / 3143 → 2769 / 2828 | 261 / 329 → 263 / 315 | 2530 / 2758 → 2481 / 2727 | 149 / 219 → 148 / 219 | 2687 / 2798 → 2589 / 2724 | 128 / 232 → 124 / 248 |
| Low, new | 2622 / 2679 → 2588 / 2662 | 113 / 181 → 112 / 159 | 2337 / 2579 → 2434 / 2659 | 101 / 198 → 105 / 188 | 2600 / 2733 → 2602 / 2724 | 110 / 229 → 113 / 207 |
| Low, saved | 2806 / 2857 → 2845 / 2923 | 262 / 321 → 258 / 308 | 2533 / 2751 → 2504 / 2732 | 152 / 220 → 148 / 231 | 2629 / 2765 → 2639 / 2756 | 128 / 236 → 126 / 235 |

[Raw samples and environment](repeat-7a43e33) · [Repeated comparison job](https://github.com/iegy/modocs/actions/runs/47485265052/job/145565368355)

Standard first edit when creating a blank XLSX improved by 210 and 189 ms. New PPTX improved by 150 and 215 ms. DOCX changed by +21 and −148 ms. Opening a saved XLSX improved by 148 and 49 ms. Its first edit varied by +42 and −31 ms. Saved PPTX improved on both runners. Subsequent operations remained in the same range.

Low-memory new XLSX first edit increased by 1454 and 80 ms. The larger increase fell in engine lease/UNO connection. In the first run this stage moved from 2671 to 4103 ms at the median while native load and preparation changed from 313 to 315 ms. In the repeat it moved from 1754 to 1851 ms. The private-engine overlap applies to Standard. Low memory uses the existing shared engine. The measured Low result remains open for diagnosis on native Windows 10 and should be checked alongside the first and next opens there.

### Where the time went on the repeat runner

The dominant phase remained the first engine lease and UNO connection. The repeat results below show medians in milliseconds. The candidate runs some Standard engine startup and controller import work at the same time, so these stage durations overlap. Native model preparation is included in the same model interval as load on the reference. The candidate records both separately.

| Memory and operation | File | App to ready | First engine | First imports | First snapshot | First model | Candidate peer / load / prepare / activate |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard, new | DOCX | 397 → 409 | 1895 → 1866 | 223 → 224 | 0 → 0 | 417 → 429 | 15 / 375 / 51 / 2 |
| Standard, new | XLSX | 407 → 411 | 1906 → 1861 | 230 → 240 | 0 → 0 | 272 → 274 | 16 / 247 / 28 / 2 |
| Standard, new | PPTX | 404 → 402 | 2000 → 1951 | 232 → 227 | 0 → 0 | 426 → 432 | 16 / 413 / 17 / 4 |
| Standard, saved | DOCX | 400 → 401 | 1995 → 1948 | 229 → 231 | 1 → 1 | 689 → 628 | 16 / 592 / 34 / 5 |
| Standard, saved | XLSX | 403 → 404 | 1895 → 1940 | 228 → 222 | 1 → 1 | 308 → 318 | 15 / 291 / 27 / 7 |
| Standard, saved | PPTX | 402 → 408 | 1894 → 1948 | 230 → 229 | 3 → 3 | 457 → 450 | 15 / 435 / 15 / 2 |
| Low, new | DOCX | 400 → 404 | 1852 → 1844 | 252 → 245 | 0 → 0 | 430 → 425 | 15 / 371 / 56 / 2 |
| Low, new | XLSX | 399 → 402 | 1754 → 1851 | 243 → 241 | 0 → 0 | 266 → 290 | 15 / 260 / 26 / 2 |
| Low, new | PPTX | 407 → 410 | 1855 → 1862 | 250 → 253 | 0 → 0 | 420 → 426 | 15 / 410 / 15 / 2 |
| Low, saved | DOCX | 406 → 413 | 1846 → 1851 | 241 → 245 | 1 → 1 | 636 → 656 | 16 / 617 / 39 / 3 |
| Low, saved | XLSX | 402 → 399 | 1863 → 1858 | 251 → 245 | 1 → 1 | 314 → 315 | 16 / 289 / 26 / 8 |
| Low, saved | PPTX | 400 → 414 | 1856 → 1867 | 251 → 246 | 3 → 3 | 445 → 449 | 15 / 436 / 16 / 2 |


## Paired results for product `c9ca2d2`

The most recent candidate Portable SHA-256 was `afc4e861a388a03e11378425880b009ed7ed0584ce12194a3df56a772ca0e4fe`. Both runners used Windows Server 2025 build 26100, 2 cores, 4 logical processors and 16 GiB RAM. The first used AMD EPYC 9V45 and the repeat used AMD EPYC 9V74. Both jobs verified the reviewed and candidate digests and recorded all 288 samples with no edit misses or keyboard retries. Each cell shows the median open / first edit in milliseconds before → after within the same runner.

### First runner

| Memory and operation | DOCX first | DOCX next | XLSX first | XLSX next | PPTX first | PPTX next |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard, new | 2690 / 2744 → 2632 / 2712 | 122 / 191 → 114 / 189 | 2606 / 2829 → 2608 / 2848 | 112 / 196 → 105 / 180 | 2672 / 2809 → 3036 / 3177 | 107 / 212 → 114 / 229 |
| Standard, saved | 3776 / 3838 → 3411 / 3469 | 263 / 327 → 277 / 356 | 2559 / 2798 → 3205 / 3466 | 143 / 223 → 153 / 250 | 3224 / 3372 → 3339 / 3468 | 127 / 251 → 130 / 251 |
| Low, new | 3351 / 3422 → 2733 / 2826 | 128 / 181 → 114 / 177 | 2858 / 3090 → 2897 / 3128 | 111 / 200 → 106 / 170 | 3126 / 3254 → 3130 / 3260 | 115 / 242 → 113 / 249 |
| Low, saved | 2952 / 3029 → 2996 / 3054 | 258 / 312 → 254 / 321 | 2734 / 2965 → 3145 / 3374 | 154 / 229 → 141 / 212 | 3344 / 3478 → 3641 / 3769 | 126 / 237 → 134 / 247 |

[Raw samples and environment](paired-c9ca2d2) · [First package comparison](https://github.com/iegy/modocs/actions/runs/47485733703/job/145568565845)

### Repeat on an independent runner

| Memory and operation | DOCX first | DOCX next | XLSX first | XLSX next | PPTX first | PPTX next |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard, new | 3977 / 4041 → 3622 / 3695 | 145 / 201 → 148 / 216 | 3359 / 3644 → 3455 / 3726 | 122 / 205 → 122 / 196 | 3779 / 3944 → 4077 / 4226 | 143 / 270 → 139 / 266 |
| Standard, saved | 4712 / 4765 → 3791 / 3865 | 323 / 397 → 329 / 388 | 3453 / 3727 → 3317 / 3584 | 161 / 243 → 181 / 261 | 3899 / 4051 → 4100 / 4261 | 167 / 302 → 175 / 313 |
| Low, new | 3440 / 3518 → 3544 / 3616 | 139 / 201 → 138 / 189 | 3350 / 3633 → 3352 / 3628 | 132 / 199 → 123 / 208 | 3450 / 3602 → 3680 / 3848 | 139 / 272 → 137 / 258 |
| Low, saved | 3638 / 3695 → 3654 / 3705 | 319 / 389 → 318 / 388 | 3399 / 3671 → 3340 / 3634 | 184 / 274 → 179 / 242 | 3636 / 3797 → 3566 / 3709 | 162 / 281 → 158 / 286 |

[Raw samples and environment](repeat-c9ca2d2) · [Same-package repeat](https://github.com/iegy/modocs/actions/runs/47486306988/job/145568688633)

In the latest Standard results, first edit of new DOCX improved by 32 and 346 ms. New XLSX increased by 19 and 82 ms, and new PPTX increased by 368 and 282 ms. First edit of saved XLSX changed by +668 and −143 ms. Saved PPTX increased by 96 and 210 ms. The early package's Standard XLSX and PPTX gains did not carry over to these repeats. Standard next open and first edit remained in a similar range. In Low memory, the new XLSX first-edit deltas were +38 and −5 ms. The earlier 1454 ms increase in that case did not recur on the latest package.

On the latest package, new Standard PPTX spent 411–475 ms longer in cold engine lease and UNO connection. Candidate peer creation took 16–20 ms, native load and preparation together took 450–577 ms, and activation took 2 ms. The largest cost and variability were in cold engine startup and connection. The first-edit time for saved or new DOCX, XLSX and PPTX depends on the operation and runner. These Windows Server tests leave performance acceptance open for Windows 10 and establish no repeatable improvement for Standard XLSX/PPTX across the current candidate runs.

### Stage medians on the same-package repeat

| Memory and operation | File | App to ready | First engine | First imports | First snapshot | First model | Candidate peer / load / prepare / activate |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard, new | DOCX | 557 → 564 | 3022 → 2811 | 300 → 313 | 0 → 0 | 537 → 564 | 20 / 487 / 76 / 3 |
| Standard, new | XLSX | 555 → 558 | 2625 → 2883 | 290 → 288 | 0 → 0 | 331 → 339 | 19 / 299 / 35 / 3 |
| Standard, new | PPTX | 570 → 563 | 2819 → 3230 | 302 → 308 | 0 → 0 | 556 → 577 | 20 / 364 / 256 / 2 |
| Standard, saved | DOCX | 559 → 575 | 2646 → 2710 | 292 → 289 | 2 → 2 | 905 → 820 | 19 / 772 / 47 / 9 |
| Standard, saved | XLSX | 556 → 569 | 2632 → 2703 | 292 → 291 | 2 → 2 | 396 → 384 | 19 / 344 / 33 / 7 |
| Standard, saved | PPTX | 566 → 572 | 2923 → 3239 | 298 → 310 | 3 → 3 | 562 → 610 | 19 / 590 / 19 / 2 |
| Low, new | DOCX | 567 → 566 | 2506 → 2609 | 325 → 314 | 0 → 0 | 533 → 542 | 19 / 469 / 72 / 3 |
| Low, new | XLSX | 559 → 562 | 2617 → 2611 | 308 → 318 | 0 → 0 | 338 → 341 | 19 / 305 / 35 / 7 |
| Low, new | PPTX | 560 → 567 | 2511 → 2713 | 310 → 315 | 0 → 0 | 536 → 570 | 25 / 321 / 273 / 2 |
| Low, saved | DOCX | 556 → 564 | 2423 → 2420 | 312 → 318 | 2 → 2 | 817 → 813 | 19 / 771 / 41 / 7 |
| Low, saved | XLSX | 564 → 561 | 2610 → 2514 | 312 → 320 | 2 → 2 | 394 → 385 | 19 / 343 / 41 / 10 |
| Low, saved | PPTX | 561 → 566 | 2641 → 2608 | 332 → 305 | 4 → 3 | 594 → 562 | 19 / 541 / 21 / 3 |


## Additional same-host replay of `c9ca2d2`

This replay used the same exact `7f7857a` and `c9ca2d2` Portable ZIPs on Windows Server 2025 build 26100 with an AMD EPYC 9V45, 2 cores, 4 logical processors and 16 GiB RAM. Both package hashes match their archived manifests. All 144 samples passed first-edit, close and original-byte checks on the first attempt. Each cell is median open / first edit in milliseconds before → after. [Windows job](https://github.com/iegy/modocs/actions/runs/47539282138/job/145733718254) · [Raw samples and environment](replay-c9ca2d2) · [Original artifact](https://github.com/iegy/modocs/actions/runs/47539282138/artifacts/15940448851)

| Memory and operation | DOCX first | DOCX next | XLSX first | XLSX next | PPTX first | PPTX next |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Standard, new | 2780 / 2841 → 2765 / 2818 | 113 / 174 → 119 / 181 | 2656 / 2905 → 2313 / 2547 | 107 / 182 → 106 / 181 | 2726 / 2860 → 2616 / 2721 | 106 / 195 → 105 / 217 |
| Standard, saved | 3288 / 3354 → 2943 / 3005 | 260 / 299 → 270 / 334 | 2543 / 2756 → 2380 / 2604 | 148 / 205 → 152 / 241 | 2761 / 2895 → 2672 / 2783 | 127 / 238 → 127 / 220 |
| Low, new | 2790 / 2876 → 2666 / 2731 | 114 / 160 → 113 / 174 | 2539 / 2775 → 2534 / 2752 | 99 / 191 → 99 / 195 | 2578 / 2682 → 2700 / 2819 | 106 / 202 → 111 / 217 |
| Low, saved | 2739 / 2818 → 2996 / 3055 | 257 / 319 → 262 / 331 | 2563 / 2814 → 2494 / 2718 | 150 / 234 → 143 / 220 | 3072 / 3203 → 3052 / 3190 | 126 / 230 → 132 / 240 |

Standard first edit when creating a blank XLSX improved by 358 ms in this replay and PPTX by 139 ms. The two earlier runs on these same binaries had increases for both formats. New PPTX in Low mode took 137 ms longer in this replay. For new Standard PPTX the UNO/engine stage was 1994 → 1936 ms and native model load and preparation were 422 → 441 ms. For XLSX those intervals were 2020 → 1850 ms and 271 → 274 ms. Cold engine startup remains the dominant phase, and the change across package versions remains variable.

## Process creation and UNO readiness on `c9ca2d2`

The detailed baseline used the same `c9ca2d2` Portable hash on Windows Server 2025 build 26100, AMD EPYC 7763, 2 cores, 4 logical processors, 16 GiB RAM and about 12.9 GiB free before the test. All 72 opening and first-edit samples passed with zero input misses or retries. Each phase is the median in milliseconds across three fresh processes for each format, operation and memory policy. [Windows job](https://github.com/iegy/modocs/actions/runs/47539987781/job/145735910317) · [Raw samples and environment](startup-c9ca2d2) · [Original artifact](https://github.com/iegy/modocs/actions/runs/47539987781/artifacts/15941770161)

| Mode | First open | Command to Office process | Process to UNO ready | Native load and preparation | First edit |
| --- | --- | ---: | ---: | ---: | ---: |
| Standard | PPTX, new | 415 | 3280 | 706 | 4626 |
| Standard | PPTX, saved | 414 | 3362 | 722 | 4767 |
| Standard | XLSX, new | 426 | 3444 | 433 | 4657 |
| Standard | XLSX, saved | 444 | 3541 | 530 | 4886 |
| Standard | DOCX, new | 456 | 3351 | 680 | 4609 |
| Standard | DOCX, saved | 426 | 3357 | 1029 | 5045 |
| Low | PPTX, new | 420 | 3373 | 700 | 4727 |
| Low | PPTX, saved | 419 | 3382 | 717 | 4792 |
| Low | XLSX, new | 428 | 3477 | 444 | 4732 |
| Low | XLSX, saved | 420 | 3363 | 499 | 4680 |

Office process creation occurred within roughly 0.4 seconds. The next 3.28–3.54 seconds elapsed after the process was created and before the UNO desktop was available for PPTX and XLSX in both policies. The process-to-UNO interval therefore includes native initialization before the connection, as well as connection overhead. DOCX shows a comparable cold interval. The first edit for a new document in Standard mode was 4.6–4.7 seconds across all three formats on this host.

## Paired process and UNO timings

This paired replay alternated the exact owner-reviewed `7f7857a` and current `c9ca2d2` Portable ZIPs on one Windows Server 2025 build 26100 host, AMD EPYC 7763, 2 cores, 4 logical processors and 16 GiB RAM. Host RAM available at the start was about 13.3 GiB. All 144 samples received the first edit on the first attempt and passed close and preservation checks. Each value is a median in milliseconds before → after. [Windows job](https://github.com/iegy/modocs/actions/runs/47540254915/job/145736762770) · [All raw samples, including following opens](paired-startup-c9ca2d2) · [Original artifact](https://github.com/iegy/modocs/actions/runs/47540254915/artifacts/15941906636)

| Mode | First open | Command to Office process | Process to UNO ready | Native load and preparation | First edit |
| --- | --- | ---: | ---: | ---: | ---: |
| Standard | PPTX, new | 622 → 420 | 3222 → 3158 | 693 → 697 | 4769 → 4501 |
| Standard | PPTX, saved | 618 → 422 | 3222 → 3349 | 708 → 720 | 4783 → 4729 |
| Standard | XLSX, new | 641 → 423 | 3225 → 3169 | 430 → 437 | 4648 → 4411 |
| Standard | XLSX, saved | 932 → 427 | 3325 → 3257 | 505 → 531 | 5180 → 4591 |
| Standard | DOCX, new | 630 → 429 | 3326 → 3145 | 689 → 672 | 4802 → 4364 |
| Standard | DOCX, saved | 635 → 430 | 3122 → 3151 | 1027 → 1035 | 4931 → 4724 |
| Low | PPTX, new | 419 → 421 | 3171 → 3271 | 686 → 689 | 4557 → 4602 |
| Low | PPTX, saved | 416 → 424 | 3167 → 3179 | 718 → 705 | 4551 → 4567 |
| Low | XLSX, new | 435 → 426 | 3473 → 3261 | 446 → 435 | 4710 → 4473 |
| Low | XLSX, saved | 423 → 445 | 3408 → 3266 | 523 → 514 | 4740 → 4600 |

In Standard, the Office process started 202 ms sooner for new PPTX and 218 ms sooner for new XLSX, consistent with the existing overlap of private Office launch and controller imports. The much longer process-to-UNO interval changed by −64 ms for new PPTX and −56 ms for new XLSX, and increased by 127 ms for saved PPTX. The largest remaining cold interval is still after process creation and before UNO readiness. First-edit changes differed across runners testing the same packages. Windows 10 performance acceptance remains open.

An independent paired repeat for the same hashes on another Windows Server 2025 build 26100 runner with an EPYC 7763 and 16 GiB RAM recorded a further 144 samples without a missed or repeated edit. In Standard, new PPTX reached the Office process in 621 → 454 ms, then UNO readiness in 3022 → 3040 ms after process creation. Its first edit was 4569 → 4408 ms. New XLSX was 611 → 420 ms, 3020 → 3038 ms and 4411 → 4235 ms for those three measures. In Low mode, new PPTX and XLSX first edits took 17 and 128 ms longer. The two detailed comparisons agree that the Standard private process starts sooner and that roughly three seconds still elapse between process creation and UNO readiness. [Windows repeat](https://github.com/iegy/modocs/actions/runs/47541817449/job/145741596731) · [Raw repeat samples](repeat-paired-startup-c9ca2d2) · [Original artifact](https://github.com/iegy/modocs/actions/runs/47541817449/artifacts/15942562034)

## Run the paired check on Windows 10

On a native Windows 10 x64 desktop, close any running MoDocs windows and open 64-bit PowerShell 7 with 7-Zip (`7z`) on `PATH`. Extract the Portable ZIP from each verified package bundle. Use product `c9ca2d2` as the baseline for this follow-up. [Baseline package bundle](https://github.com/iegy/modocs/actions/runs/47485733703/artifacts/15918571734)

From the checkout, set `$candidateHash` to the SHA-256 in the candidate package manifest. Use a fresh output directory. Keep the desktop unlocked for the native pointer and keyboard steps.

```powershell
./src/windows/shell/test/workspace/opening-probe.ps1 -Windows10 `
  -Baseline C:\MoDocs-test\before\MoDocs-portable-x64.zip `
  -Candidate C:\MoDocs-test\after\MoDocs-portable-x64.zip `
  -CandidateSha256 $candidateHash -Evidence C:\MoDocs-test\r10-open -Samples 3
```

Use `-Samples 1` for a quick check. Three samples alternate the package order and record first/next, new/saved, Standard/Low and DOCX/XLSX/PPTX on the same host. The evidence directory includes raw CSVs, OS and CPU details, visible and available RAM, package and fixture SHA-256 hashes and native input attempts. Compare `open_ms` and `first_edit_ms` together. First-open rows also record the time from command to the embedded Office process creation (`office_process_ms`), to the successful UNO desktop connection (`uno_ready_ms`), and the interval between those events (`process_to_uno_ms`). These timestamps use the same host clock and supplement the monotonic shell timings. A blank interval means the package did not emit the connection marker. An edit reported as `-1` did not arrive and must be counted as a miss when summarizing results.
