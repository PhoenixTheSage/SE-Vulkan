#include "../src/gpu_source_rows.h"
#include <iostream>
#include <stdexcept>
using namespace gpu_scene;
int main(){try{
    uint32_t checks=0;auto require=[&](bool ok,const char* label){if(!ok)throw std::runtime_error(label);++checks;};
    {
        SourceRows rows;rows.retire(100,10,true,5);
        rows.advance(8,40,40,4);require(rows.take(1,true)==UINT32_MAX,"a range was reused before its queued frames settled");
        rows.advance(9,42,41,4);require(rows.take(1,true)==UINT32_MAX,"a range was reused before its submission completed");
        rows.advance(10,50,42,4);require(rows.free_rows(true)==10&&rows.waiting()==0,"a settled range whose submission completed was not freed");
        require(rows.take(4,false)==UINT32_MAX,"cube rows were handed to a non-cube source");
        require(rows.take(4,true)==100&&rows.take(6,true)==104&&rows.free_rows(true)==0,"first fit did not split the freed range");
    }
    {
        SourceRows rows;rows.retire(0,4,false,1);rows.retire(8,4,false,1);rows.retire(4,4,false,1);rows.advance(5,10,10,4);
        require(rows.free_rows(false)==12&&rows.take(12,false)==0,"adjacent freed ranges did not merge");
        require(rows.take(1,false)==UINT32_MAX,"an empty free list handed out rows");
        rows.give_back(0,12,false);require(rows.take(5,false)==0&&rows.take(7,false)==5,"an abandoned plan's rows did not return");
    }
    {
        SourceRows rows;rows.retire(10,3,true,1);rows.advance(5,10,10,4);rows.retire(20,3,true,5);rows.reset();
        require(rows.free_rows(true)==0&&rows.waiting()==0,"a publication kept retired or free rows");
        rows.retire(0,0,true,1);require(rows.waiting()==0,"an empty range was retired");
    }
    std::cout<<"gpu_source_rows: "<<checks<<" checks passed\n";return 0;
}catch(const std::exception& e){std::cerr<<"gpu_source_rows: "<<e.what()<<"\n";return 1;}}
