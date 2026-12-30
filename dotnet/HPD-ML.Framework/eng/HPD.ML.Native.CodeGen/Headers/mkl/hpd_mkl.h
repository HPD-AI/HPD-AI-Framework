/*
 * The part of Intel oneMKL's C interface that HPD ML calls, written by HPD ML. It is not Intel's header: Intel's licence
 * does not clearly allow copying that one here. The names and values are the published CBLAS and oneMKL interface, for
 * the LP64 library (MKL_INT is int). repin.sh has the compiler compare every line with Intel's own headers.
 */
#ifndef HPD_MKL_H
#define HPD_MKL_H

#include <stddef.h>

/* Left out when this file is compiled after Intel's headers, which define these themselves. */
#ifndef HPD_MKL_AFTER_INTEL
typedef enum CBLAS_LAYOUT { CblasRowMajor = 101, CblasColMajor = 102 } CBLAS_LAYOUT;
typedef enum CBLAS_TRANSPOSE { CblasNoTrans = 111, CblasTrans = 112, CblasConjTrans = 113 } CBLAS_TRANSPOSE;
typedef enum CBLAS_STORAGE { CblasPacked = 151 } CBLAS_STORAGE;
typedef enum CBLAS_IDENTIFIER { CblasAMatrix = 161, CblasBMatrix = 162 } CBLAS_IDENTIFIER;

typedef struct {
    int MajorVersion;
    int MinorVersion;
    int UpdateVersion;
    int PatchVersion;
    char* ProductStatus;
    char* Build;
    char* Processor;
    char* Platform;
} MKLVersion;
#endif

void cblas_sgemm(const CBLAS_LAYOUT Layout, const CBLAS_TRANSPOSE TransA, const CBLAS_TRANSPOSE TransB,
                 const int M, const int N, const int K, const float alpha, const float* A, const int lda,
                 const float* B, const int ldb, const float beta, float* C, const int ldc);
size_t cblas_sgemm_pack_get_size(const CBLAS_IDENTIFIER identifier, const int M, const int N, const int K);
void cblas_sgemm_pack(const CBLAS_LAYOUT Layout, const CBLAS_IDENTIFIER identifier, const CBLAS_TRANSPOSE Trans,
                      const int M, const int N, const int K, const float alpha, const float* src, const int ld,
                      float* dest);
/* TransA and TransB take a CBLAS_TRANSPOSE value or CblasPacked. */
void cblas_sgemm_compute(const CBLAS_LAYOUT Layout, const int TransA, const int TransB, const int M, const int N,
                         const int K, const float* A, const int lda, const float* B, const int ldb, const float beta,
                         float* C, const int ldc);

int MKL_Set_Num_Threads_Local(int nth);
void MKL_Get_Version(MKLVersion* ver);

#endif
